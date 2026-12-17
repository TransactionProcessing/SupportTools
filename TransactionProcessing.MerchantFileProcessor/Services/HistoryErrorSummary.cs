namespace TransactionProcessing.MerchantFileProcessor.Services;

public static class HistoryErrorSummary
{
    public static int MaximumLength { get; } = 2048;

    public static string? Bound(string? message)
    {
        if (string.IsNullOrWhiteSpace(message)) return null;
        return message.Length <= MaximumLength ? message : message[..(MaximumLength - 1)] + "…";
    }

    public static string? FromException(Exception exception) =>
        Bound(exception is AggregateException aggregate
            ? string.Join(Environment.NewLine, aggregate.Flatten().InnerExceptions.Select(ex => $"{ex.GetType().Name}: {ex.Message}"))
            : $"{exception.GetType().Name}: {exception.Message}");
}
