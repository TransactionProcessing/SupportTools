namespace TransactionProcessing.MerchantFileProcessor.Services;

internal sealed record ArchiveTable(HistoryStatement CreateSql, HistoryStatement SelectSql, HistoryStatement InsertSql);

internal static class HistoryArchiveTables
{
    internal static readonly ArchiveTable[] All =
    [
        new(HistoryStatement.CreateFiles, HistoryStatement.ReadFile, HistoryStatement.InsertFile),
        new(HistoryStatement.CreateLines, HistoryStatement.ReadLine, HistoryStatement.InsertLine),
        new(HistoryStatement.CreateRuns, HistoryStatement.ReadRun, HistoryStatement.InsertRun)
    ];
}
