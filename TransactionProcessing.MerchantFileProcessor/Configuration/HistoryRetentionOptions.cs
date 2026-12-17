namespace TransactionProcessing.MerchantFileProcessor.Configuration;

public sealed class HistoryRetentionOptions
{
    public string ArchiveDirectory { get; init; } = "history-archive";
    public int ArchiveAfterDays { get; init; } = 7;
    public int RetainDays { get; init; } = 14;
    public int CleanupIntervalHours { get; init; } = 24;
    public int BatchSize { get; init; } = 50;

    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(ArchiveDirectory) || ArchiveAfterDays < 1 ||
            RetainDays <= ArchiveAfterDays || CleanupIntervalHours < 1 ||
            CleanupIntervalHours > 168 || BatchSize < 1 || BatchSize > 500)
        {
            throw new InvalidOperationException("Invalid HistoryRetention settings.");
        }
    }
}
