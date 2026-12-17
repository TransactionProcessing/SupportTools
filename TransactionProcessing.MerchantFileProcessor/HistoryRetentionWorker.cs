using TransactionProcessing.MerchantFileProcessor.Configuration;
using TransactionProcessing.MerchantFileProcessor.Services;

namespace TransactionProcessing.MerchantFileProcessor;

public sealed class HistoryRetentionWorker(HistoryArchiveStore store, HistoryRetentionOptions options,
    ILogger<HistoryRetentionWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var result = await store.RunAsync(DateTimeOffset.UtcNow, stoppingToken);
                logger.LogInformation("History cleanup archived {Files} files, {Lines} lines, {Runs} runs ({Bytes} payload bytes). Expired {DeletedFiles} files, {DeletedLines} lines, {DeletedRuns} runs.",
                    result.Files, result.Lines, result.Runs, result.PayloadBytes, result.DeletedFiles, result.DeletedLines, result.DeletedRuns);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex) { logger.LogError(ex, "History cleanup failed; retrying at the next interval"); }

            try { await Task.Delay(TimeSpan.FromHours(options.CleanupIntervalHours), stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
        }
    }
}
