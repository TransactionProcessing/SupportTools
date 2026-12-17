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
    private static readonly string[] Tables = ["FileSendRecords", "FileSendRecordLineStatuses", "MerchantRunRecords"];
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
            Execute(source, null, "CREATE TABLE IF NOT EXISTS HistoryArchiveIdentity (Id INTEGER PRIMARY KEY CHECK(Id = 1), Identity TEXT NOT NULL)");
            Execute(source, null, "INSERT OR IGNORE INTO HistoryArchiveIdentity VALUES (1, $identity)", ("$identity", Guid.NewGuid().ToString("D")));
            await using var archive = OpenArchive();
            await archive.OpenAsync(cancellationToken);
            RegisterDates(archive);
            if (Convert.ToInt64(Scalar(archive, null, "SELECT count(*) FROM sqlite_schema WHERE type = 'table' AND name NOT LIKE 'sqlite_%'")) == 0)
                Execute(archive, null, "PRAGMA auto_vacuum = INCREMENTAL");
            var counts = new long[3];
            var deleted = new long[3];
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

                    var batchCounts = new long[3];
                    long batchBytes = 0;
                    foreach (var id in ids)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (tableIndex == 0)
                            Execute(archive, archiveTx, "DELETE FROM FileSendRecordLineStatuses WHERE FileSendRecordId = $id", ("$id", id));
                        CopyRow(source, liveTx, archive, archiveTx, Tables[tableIndex], "Id", id, batchCounts, ref batchBytes, tableIndex);
                        if (tableIndex == 0)
                        {
                            foreach (var lineId in ReadIds(source, liveTx,
                                "SELECT Id FROM FileSendRecordLineStatuses WHERE FileSendRecordId = $id", ("$id", id)))
                                CopyRow(source, liveTx, archive, archiveTx, Tables[1], "Id", lineId, batchCounts, ref batchBytes, 1);
                        }
                    }
                    archiveTx.Commit();
                    foreach (var id in ids)
                    {
                        if (tableIndex == 0)
                            Execute(source, liveTx, "DELETE FROM FileSendRecordLineStatuses WHERE FileSendRecordId = $id", ("$id", id));
                        Execute(source, liveTx, $"DELETE FROM {Tables[tableIndex]} WHERE Id = $id", ("$id", id));
                    }
                    liveTx.Commit();
                    for (var i = 0; i < 3; i++) counts[i] += batchCounts[i];
                    bytes += batchBytes;
                }
            }

            var cutoff = now.AddDays(-options.RetainDays).UtcTicks;
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                using var tx = archive.BeginTransaction();
                var fileIds = ReadIds(archive, tx, "SELECT Id FROM FileSendRecords WHERE utc_ticks(ProcessedUtc) <= $cutoff ORDER BY Id LIMIT $limit",
                    ("$cutoff", cutoff), ("$limit", options.BatchSize));
                foreach (var id in fileIds)
                {
                    deleted[1] += Execute(archive, tx, "DELETE FROM FileSendRecordLineStatuses WHERE FileSendRecordId = $id", ("$id", id));
                    deleted[0] += Execute(archive, tx, "DELETE FROM FileSendRecords WHERE Id = $id", ("$id", id));
                }
                var runs = Execute(archive, tx, "DELETE FROM MerchantRunRecords WHERE Id IN (SELECT Id FROM MerchantRunRecords WHERE utc_ticks(CompletedUtc) <= $cutoff ORDER BY Id LIMIT $limit)",
                    ("$cutoff", cutoff), ("$limit", options.BatchSize));
                deleted[2] += runs;
                tx.Commit();
                if (fileIds.Count == 0 && runs == 0) break;
            }
            ReclaimIncrementally(source);
            ReclaimIncrementally(archive);
            return new(counts[0], counts[1], counts[2], deleted[0], deleted[1], deleted[2], bytes);
        }
        finally { gate.Release(); }
    }

    public string ArchivePath => Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, options.ArchiveDirectory, "history.sqlite"));

    internal SqliteConnection OpenArchive() => new(new SqliteConnectionStringBuilder
    {
        DataSource = ArchivePath, Mode = SqliteOpenMode.ReadWriteCreate, ForeignKeys = true
    }.ToString());

    private static void RegisterDates(SqliteConnection connection) =>
        connection.CreateFunction<string?, long>("utc_ticks", value => value is null ? 0 :
            DateTimeOffset.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal).UtcTicks, isDeterministic: true);

    private static void EnsureArchive(SqliteConnection source, SqliteTransaction liveTx, SqliteConnection archive, SqliteTransaction archiveTx)
    {
        var identity = Scalar(source, liveTx, "SELECT Identity FROM HistoryArchiveIdentity WHERE Id = 1");
        Execute(archive, archiveTx, "CREATE TABLE IF NOT EXISTS HistoryArchiveIdentity (Id INTEGER PRIMARY KEY CHECK(Id = 1), Identity TEXT NOT NULL)");
        Execute(archive, archiveTx, "INSERT OR IGNORE INTO HistoryArchiveIdentity VALUES (1, $identity)", ("$identity", identity));
        if (!Equals(identity, Scalar(archive, archiveTx, "SELECT Identity FROM HistoryArchiveIdentity WHERE Id = 1")))
            throw new InvalidOperationException("Archive belongs to a different live database.");
        foreach (var table in Tables)
        {
            var sql = (string?)Scalar(source, liveTx, "SELECT sql FROM sqlite_schema WHERE type = 'table' AND name = $name", ("$name", table))
                ?? throw new InvalidOperationException($"Missing history table {table}.");
            Execute(archive, archiveTx, sql.Replace($"CREATE TABLE \"{table}\"", $"CREATE TABLE IF NOT EXISTS \"{table}\"", StringComparison.Ordinal)
                .Replace($"CREATE TABLE {table} ", $"CREATE TABLE IF NOT EXISTS {table} ", StringComparison.Ordinal)
                .Replace($"CREATE TABLE {table}(", $"CREATE TABLE IF NOT EXISTS {table}(", StringComparison.Ordinal));
        }
        Execute(archive, archiveTx, "CREATE INDEX IF NOT EXISTS IX_ArchiveLines_File ON FileSendRecordLineStatuses (FileSendRecordId, LineNumber)");
    }

    private List<long> EligibleIds(SqliteConnection source, SqliteTransaction tx, int table, DateTimeOffset now)
    {
        var cutoff = now.AddDays(-options.ArchiveAfterDays).UtcTicks;
        var today = new DateTimeOffset(now.UtcDateTime.Date, TimeSpan.Zero).UtcTicks;
        var sql = table == 0 ? """
            SELECT f.Id FROM FileSendRecords f
            WHERE utc_ticks(f.ProcessedUtc) <= $cutoff AND utc_ticks(f.ScheduledRunUtc) < $today
              AND (f.Status <> 'Succeeded' OR (f.ProcessingCompleted = 1 AND EXISTS (
                SELECT 1 FROM MerchantRunRecords r WHERE r.MerchantId = f.MerchantId
                AND r.ScheduledRunUtc = f.ScheduledRunUtc AND r.Status = 'Succeeded')))
            ORDER BY f.Id LIMIT $limit
            """ : """
            SELECT r.Id FROM MerchantRunRecords r
            WHERE utc_ticks(r.CompletedUtc) <= $cutoff AND utc_ticks(r.ScheduledRunUtc) < $today
              AND NOT EXISTS (SELECT 1 FROM FileSendRecords f WHERE f.MerchantId = r.MerchantId
                AND f.ScheduledRunUtc = r.ScheduledRunUtc)
            ORDER BY r.Id LIMIT $limit
            """;
        return ReadIds(source, tx, sql, ("$cutoff", cutoff), ("$today", today), ("$limit", options.BatchSize));
    }

    private static void CopyRow(SqliteConnection source, SqliteTransaction liveTx, SqliteConnection archive,
        SqliteTransaction archiveTx, string table, string key, long id, long[] counts, ref long bytes, int index)
    {
        string[] columns;
        object[] values;
        using (var command = Command(source, liveTx, $"SELECT * FROM {table} WHERE {key} = $id", ("$id", id)))
        using (var reader = command.ExecuteReader())
        {
            if (!reader.Read()) throw new InvalidOperationException("History row disappeared.");
            columns = Enumerable.Range(0, reader.FieldCount).Select(reader.GetName).ToArray();
            values = new object[reader.FieldCount];
            reader.GetValues(values);
        }
        var names = string.Join(",", columns.Select(c => $"\"{c}\""));
        var args = values.Select((v, i) => (Name: $"$p{i}", Value: (object?)v)).ToArray();
        Execute(archive, archiveTx, $"INSERT OR REPLACE INTO {table} ({names}) VALUES ({string.Join(",", args.Select(a => a.Item1))})", args);
        using var verify = Command(archive, archiveTx, $"SELECT {names} FROM {table} WHERE {key} = $id", ("$id", id));
        using var check = verify.ExecuteReader();
        if (!check.Read()) throw new InvalidOperationException("Archive verification failed.");
        var copied = new object[check.FieldCount];
        check.GetValues(copied);
        if (!values.SequenceEqual(copied)) throw new InvalidOperationException("Archive data differs from source.");
        counts[index]++;
        bytes += values.Sum(v => v is string s ? (long)System.Text.Encoding.UTF8.GetByteCount(s) : v is DBNull ? 0L : 8L);
    }

    private static void ReclaimIncrementally(SqliteConnection connection)
    {
        if (Convert.ToInt32(Scalar(connection, null, "PRAGMA auto_vacuum")) == 2)
            Execute(connection, null, "PRAGMA incremental_vacuum(128)");
    }

    private static SqliteCommand Command(SqliteConnection connection, SqliteTransaction? tx, string sql, params (string, object?)[] args)
    {
        var command = connection.CreateCommand();
        command.Transaction = tx;
        command.CommandText = sql;
        foreach (var (name, value) in args) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return command;
    }

    private static int Execute(SqliteConnection c, SqliteTransaction? tx, string sql, params (string, object?)[] args)
    {
        using var command = Command(c, tx, sql, args);
        return command.ExecuteNonQuery();
    }

    private static object? Scalar(SqliteConnection c, SqliteTransaction? tx, string sql, params (string, object?)[] args)
    {
        using var command = Command(c, tx, sql, args);
        return command.ExecuteScalar();
    }

    private static List<long> ReadIds(SqliteConnection c, SqliteTransaction tx, string sql, params (string, object?)[] args)
    {
        using var command = Command(c, tx, sql, args);
        using var reader = command.ExecuteReader();
        List<long> ids = [];
        while (reader.Read()) ids.Add(reader.GetInt64(0));
        return ids;
    }
}
