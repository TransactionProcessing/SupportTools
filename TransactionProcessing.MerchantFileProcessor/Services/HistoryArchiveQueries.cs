using System.Data.Common;
using Microsoft.Data.Sqlite;

namespace TransactionProcessing.MerchantFileProcessor.Services;

public sealed record ArchivedHistoryRow(string Kind, long Id, string MerchantId, string? FileName,
    string Status, DateTimeOffset Timestamp, string? Error);
public sealed record ArchivedLine(int LineNumber, string Status, string? TransactionId, string? Reason, string? Data);

public sealed partial class HistoryArchiveStore
{
    public async Task<IReadOnlyList<ArchivedHistoryRow>> SearchAsync(string? merchant, string? file,
        DateOnly? from, DateOnly? through, int page, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (!File.Exists(ArchivePath)) return [];
        await using var connection = OpenReadOnly();
        await connection.OpenAsync(cancellationToken);
        RegisterDates(connection);
        using var command = Command(connection, null, HistoryStatement.SearchHistory, SearchParameters(merchant, file, from, through, page, now));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        List<ArchivedHistoryRow> rows = [];
        while (await reader.ReadAsync(cancellationToken))
            rows.Add(ReadHistoryRow(reader));
        return rows;
    }

    private (string, object?)[] SearchParameters(string? merchant, string? file, DateOnly? from,
        DateOnly? through, int page, DateTimeOffset now) =>
    [
        ("$expiry", now.AddDays(-options.RetainDays).UtcTicks), ("$merchant", merchant?.Trim() ?? ""),
        ("$file", file?.Trim() ?? ""), ("$from", from?.ToDateTime(TimeOnly.MinValue).Ticks ?? 0L),
        ("$until", EndExclusiveTicks(through)), ("$offset", (long)Math.Clamp(page, 0, 100000) * 100)
    ];

    private static long EndExclusiveTicks(DateOnly? through) =>
        through.HasValue && through.Value < DateOnly.MaxValue
            ? through.Value.AddDays(1).ToDateTime(TimeOnly.MinValue).Ticks : DateTime.MaxValue.Ticks;

    private static ArchivedHistoryRow ReadHistoryRow(DbDataReader reader) =>
        new(reader.GetString(0), reader.GetInt64(1), reader.GetString(2),
            reader.IsDBNull(3) ? null : reader.GetString(3), reader.GetString(4),
            new DateTimeOffset(reader.GetInt64(5), TimeSpan.Zero), reader.IsDBNull(6) ? null : reader.GetString(6));

    public async Task<IReadOnlyList<ArchivedLine>> GetLinesAsync(long fileId, int page, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (!File.Exists(ArchivePath)) return [];
        await using var connection = OpenReadOnly();
        await connection.OpenAsync(cancellationToken);
        RegisterDates(connection);
        using var command = Command(connection, null, HistoryStatement.ReadFileLines, ("$id", fileId), ("$expiry", now.AddDays(-options.RetainDays).UtcTicks),
            ("$offset", (long)Math.Clamp(page, 0, 100000) * 1000));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        List<ArchivedLine> lines = [];
        while (await reader.ReadAsync(cancellationToken))
            lines.Add(new(reader.GetInt32(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3), reader.IsDBNull(4) ? null : reader.GetString(4)));
        return lines;
    }

    private SqliteConnection OpenReadOnly() => new(new SqliteConnectionStringBuilder
        { DataSource = ArchivePath, Mode = SqliteOpenMode.ReadOnly }.ToString());
}
