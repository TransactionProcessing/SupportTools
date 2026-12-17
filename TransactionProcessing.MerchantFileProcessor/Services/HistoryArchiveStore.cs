using System.Globalization;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using TransactionProcessing.MerchantFileProcessor.Configuration;
using TransactionProcessing.MerchantFileProcessor.Persistence;

namespace TransactionProcessing.MerchantFileProcessor.Services;

public sealed record ArchiveResult(long Files, long Lines, long Runs, long DeletedFiles,
    long DeletedLines, long DeletedRuns, long PayloadBytes);

public sealed partial class HistoryArchiveStore(
    IDbContextFactory<MerchantFileProcessorDbContext> contextFactory,
    HistoryRetentionOptions options)
{
    private sealed class BatchStatistics
    {
        public long[] Counts { get; } = new long[3];
        public long Bytes { get; set; }
    }
    private readonly SemaphoreSlim gate = new(1, 1);

    public async Task<ArchiveResult> RunAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        options.Validate();
        await gate.WaitAsync(cancellationToken);
        try
        {
            await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
            await context.Database.OpenConnectionAsync(cancellationToken);
            var source = (SqliteConnection)context.Database.GetDbConnection();
            RegisterDates(source);
            var path = ArchivePath;
            var sourcePath = new SqliteConnectionStringBuilder(source.ConnectionString).DataSource;
            if (string.Equals(Path.GetFullPath(sourcePath), path, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Archive and live database must be different files.");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            // Persist the identity before any archive commit, including the first batch.
            Execute(source, null, HistoryStatement.CreateIdentity);
            Execute(source, null, HistoryStatement.InsertIdentity, ("$identity", Guid.NewGuid().ToString("D")));
            await using var archive = OpenArchive();
            await archive.OpenAsync(cancellationToken);
            RegisterDates(archive);
            if (Convert.ToInt64(Scalar(archive, null, HistoryStatement.CountTables)) == 0)
                Execute(archive, null, HistoryStatement.EnableIncrementalVacuum);
            var counts = new long[3];
            long bytes = 0;

            // Each batch holds the live write lock until the verified archive commit and live deletion.
            foreach (var tableIndex in new[] { 0, 2 })
            {
                while (true)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    using var liveTx = source.BeginTransaction(deferred: false);
                    using var archiveTx = archive.BeginTransaction();
                    EnsureArchive(source, liveTx, archive, archiveTx);
                    var ids = EligibleIds(source, liveTx, tableIndex, now);
                    if (ids.Count == 0)
                    {
                        archiveTx.Commit();
                        liveTx.Commit();
                        break;
                    }

                    var batch = new BatchStatistics();
                    foreach (var id in ids)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (tableIndex == 0)
                            Execute(archive, archiveTx, HistoryStatement.DeleteLines, ("$id", id));
                        CopyRow(source, liveTx, archive, archiveTx, tableIndex, id, batch);
                        if (tableIndex == 0)
                        {
                            foreach (var lineId in ReadIds(source, liveTx,
                                HistoryStatement.FindLines, ("$id", id)))
                                CopyRow(source, liveTx, archive, archiveTx, 1, lineId, batch);
                        }
                    }
                    archiveTx.Commit();
                    foreach (var id in ids)
                    {
                        if (tableIndex == 0)
                            Execute(source, liveTx, HistoryStatement.DeleteLines, ("$id", id));
                        Execute(source, liveTx, tableIndex == 0
                            ? HistoryStatement.DeleteFile
                            : HistoryStatement.DeleteRun, ("$id", id));
                    }
                    liveTx.Commit();
                    for (var i = 0; i < 3; i++) counts[i] += batch.Counts[i];
                    bytes += batch.Bytes;
                }
            }

            var deleted = ExpireArchive(archive, now, cancellationToken);
            ReclaimIncrementally(source);
            ReclaimIncrementally(archive);
            return new(counts[0], counts[1], counts[2], deleted[0], deleted[1], deleted[2], bytes);
        }
        finally { gate.Release(); }
    }

    public string ArchivePath => Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, options.ArchiveDirectory, "history.sqlite"));

    private long[] ExpireArchive(SqliteConnection archive, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var deleted = new long[3];
        var cutoff = now.AddDays(-options.RetainDays).UtcTicks;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var tx = archive.BeginTransaction();
            var fileIds = ReadIds(archive, tx, HistoryStatement.FindExpiredFiles,
                ("$cutoff", cutoff), ("$limit", options.BatchSize));
            foreach (var id in fileIds)
            {
                deleted[1] += ExecuteCount(archive, tx, HistoryStatement.DeleteLines, ("$id", id));
                deleted[0] += ExecuteCount(archive, tx, HistoryStatement.DeleteFile, ("$id", id));
            }
            var runs = ExecuteCount(archive, tx, HistoryStatement.DeleteExpiredRuns,
                ("$cutoff", cutoff), ("$limit", options.BatchSize));
            deleted[2] += runs;
            tx.Commit();
            if (fileIds.Count == 0 && runs == 0) return deleted;
        }
    }

    internal SqliteConnection OpenArchive() => new(new SqliteConnectionStringBuilder
    {
        DataSource = ArchivePath, Mode = SqliteOpenMode.ReadWriteCreate, ForeignKeys = true
    }.ToString());

    private static void RegisterDates(SqliteConnection connection) =>
        connection.CreateFunction<string?, long>("utc_ticks", value => value is null ? 0 :
            DateTimeOffset.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal).UtcTicks, isDeterministic: true);

    private static void EnsureArchive(SqliteConnection source, SqliteTransaction liveTx, SqliteConnection archive, SqliteTransaction archiveTx)
    {
        var identity = Scalar(source, liveTx, HistoryStatement.ReadIdentity);
        Execute(archive, archiveTx, HistoryStatement.CreateIdentity);
        Execute(archive, archiveTx, HistoryStatement.InsertIdentity, ("$identity", identity));
        if (!Equals(identity, Scalar(archive, archiveTx, HistoryStatement.ReadIdentity)))
            throw new InvalidOperationException("Archive belongs to a different live database.");
        foreach (var table in HistoryArchiveTables.All)
            Execute(archive, archiveTx, table.CreateSql);
        Execute(archive, archiveTx, HistoryStatement.IndexLines);
    }

    private List<long> EligibleIds(SqliteConnection source, SqliteTransaction tx, int table, DateTimeOffset now)
    {
        var cutoff = now.AddDays(-options.ArchiveAfterDays).UtcTicks;
        var today = new DateTimeOffset(now.UtcDateTime.Date, TimeSpan.Zero).UtcTicks;
        var sql = table == 0 ? HistoryStatement.FindEligibleFiles : HistoryStatement.FindEligibleRuns;
        return ReadIds(source, tx, sql, ("$cutoff", cutoff), ("$today", today), ("$limit", options.BatchSize));
    }

    private static void CopyRow(SqliteConnection source, SqliteTransaction liveTx, SqliteConnection archive,
        SqliteTransaction archiveTx, int index, long id, BatchStatistics batch)
    {
        var table = HistoryArchiveTables.All[index];
        string[] columns;
        object[] values;
        using (var command = Command(source, liveTx, table.SelectSql, ("$id", id)))
        using (var reader = command.ExecuteReader())
        {
            if (!reader.Read()) throw new InvalidOperationException("History row disappeared.");
            columns = Enumerable.Range(0, reader.FieldCount).Select(reader.GetName).ToArray();
            values = new object[reader.FieldCount];
            reader.GetValues(values);
        }
        var args = values.Select((v, i) => (Name: "$" + columns[i], Value: (object?)v)).ToArray();
        Execute(archive, archiveTx, table.InsertSql, args);
        using var verify = Command(archive, archiveTx, table.SelectSql, ("$id", id));
        using var check = verify.ExecuteReader();
        if (!check.Read()) throw new InvalidOperationException("Archive verification failed.");
        var copied = new object[check.FieldCount];
        check.GetValues(copied);
        if (!values.SequenceEqual(copied)) throw new InvalidOperationException("Archive data differs from source.");
        batch.Counts[index]++;
        batch.Bytes += values.Sum(v => v is string s ? (long)System.Text.Encoding.UTF8.GetByteCount(s) : v is DBNull ? 0L : 8L);
    }

    private static void ReclaimIncrementally(SqliteConnection connection)
    {
        if (Convert.ToInt32(Scalar(connection, null, HistoryStatement.ReadVacuumMode)) == 2)
            Execute(connection, null, HistoryStatement.VacuumPages);
    }

    private static SqliteCommand Command(SqliteConnection connection, SqliteTransaction? tx, HistoryStatement statement, params (string, object?)[] args)
    {
        var command = HistorySql.CreateCommand(statement, connection, tx);
        foreach (var (name, value) in args) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return command;
    }

    private static void Execute(SqliteConnection c, SqliteTransaction? tx, HistoryStatement sql, params (string, object?)[] args)
    {
        using var command = Command(c, tx, sql, args);
        command.ExecuteNonQuery();
    }

    private static int ExecuteCount(SqliteConnection c, SqliteTransaction? tx, HistoryStatement sql, params (string, object?)[] args)
    {
        using var command = Command(c, tx, sql, args);
        return command.ExecuteNonQuery();
    }

    private static object? Scalar(SqliteConnection c, SqliteTransaction? tx, HistoryStatement sql, params (string, object?)[] args)
    {
        using var command = Command(c, tx, sql, args);
        return command.ExecuteScalar();
    }

    private static List<long> ReadIds(SqliteConnection c, SqliteTransaction tx, HistoryStatement sql, params (string, object?)[] args)
    {
        using var command = Command(c, tx, sql, args);
        using var reader = command.ExecuteReader();
        List<long> ids = [];
        while (reader.Read()) ids.Add(reader.GetInt64(0));
        return ids;
    }
}
