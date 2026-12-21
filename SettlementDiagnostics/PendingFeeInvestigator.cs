using System.Text.Json;
using EventStore.Client;
using KurrentDB.Client;

public record PendingFee(Guid TransactionId, Guid FeeId, decimal Value, DateTimeOffset AddedAt);
public record SupportEvent(string Source, string Type, DateTimeOffset Timestamp, Guid? SettlementId = null,
    decimal? Value = null, DateTimeOffset? DueDate = null);
public record FeeProjection(Guid TransactionId, Guid FeeId, decimal CalculatedValue, bool IsSettled);
public record PendingAnalysis(Guid TransactionId, Guid FeeId, decimal Value, DateTimeOffset AddedAt,
    double AgeHours, DateTimeOffset? DueDate, string State, string NextStep,
    IReadOnlyList<SupportEvent>? Events = null, FeeProjection? Projection = null, bool? TransactionHistoryComplete = null,
    bool? ProjectionAvailable = null);

public static class PendingFeeInvestigator
{
    private const int MaxTransactions = 50;
    private const int MaxEvents = 2000;
    public record TransactionEvidence(bool Complete, bool Available, Dictionary<Guid, DateTimeOffset> DueDates,
        Dictionary<Guid, Guid> Settlements, Dictionary<Guid, List<SupportEvent>>? Events = null);

    public static async Task<IReadOnlyList<PendingAnalysis>> AnalyzeAsync(KurrentDBClient client,
        IReadOnlyList<PendingFee> fees, Guid estate, Guid merchant, Guid settlement,
        IReadOnlyList<FeeProjection>? projections, CancellationToken ct)
    {
        using var gate = new SemaphoreSlim(4);
        var tasks = fees.GroupBy(f => f.TransactionId).Take(MaxTransactions).Select(async group =>
        {
            await gate.WaitAsync(ct);
            try { return (group.Key, Evidence: await ReadTransaction(client, group.Key, estate, merchant, ct)); }
            finally { gate.Release(); }
        });
        var evidence = (await Task.WhenAll(tasks)).ToDictionary(x => x.Key, x => x.Evidence);
        var projectionLookup = projections?.ToLookup(p => (p.TransactionId, p.FeeId));
        var now = DateTimeOffset.UtcNow;
        return fees.Select(f =>
        {
            evidence.TryGetValue(f.TransactionId, out var tx);
            var result = Classify(f, tx, settlement, now);
            var projection = projectionLookup?[(f.TransactionId, f.FeeId)].FirstOrDefault();
            return result with { Projection = projection, ProjectionAvailable = projections is not null };
        }).OrderByDescending(f => f.AgeHours).ToList();
    }

    private static async Task<TransactionEvidence> ReadTransaction(KurrentDBClient client, Guid transaction,
        Guid estate, Guid merchant, CancellationToken ct)
    {
        Dictionary<Guid, DateTimeOffset> due = [];
        Dictionary<Guid, Guid> settled = [];
        Dictionary<Guid, List<SupportEvent>> events = [];
        try
        {
            var read = client.ReadStreamAsync(Direction.Backwards, $"TransactionAggregate-{transaction:N}",
                StreamPosition.End, maxCount: MaxEvents + 1, cancellationToken: ct);
            if (await read.ReadState == ReadState.StreamNotFound) return new(false, false, due, settled);
            int count = 0;
            await foreach (var item in read.WithCancellation(ct))
            {
                if (++count > MaxEvents) return new(false, true, due, settled);
                var ev = item.Event;
                if (ev.EventType is not ("MerchantFeePendingSettlementAddedToTransactionEvent" or "SettledMerchantFeeAddedToTransactionEvent")) continue;
                using var json = JsonDocument.Parse(ev.Data);
                var root = json.RootElement;
                JsonElement Get(string name)
                {
                    foreach (var p in root.EnumerateObject())
                        if (string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)) return p.Value;
                    throw new InvalidDataException("Transaction event property missing.");
                }
                if (Get("transactionId").GetGuid() != transaction || Get("estateId").GetGuid() != estate ||
                    Get("merchantId").GetGuid() != merchant) return new(false, false, [], []);
                var fee = Get("feeId").GetGuid();
                var timestamp = new DateTimeOffset(ev.Created.ToUniversalTime());
                if (!events.TryGetValue(fee, out var history)) events[fee] = history = [];
                if (ev.EventType == "MerchantFeePendingSettlementAddedToTransactionEvent")
                {
                    var date = Get("settlementDueDate").GetDateTimeOffset();
                    due.TryAdd(fee, date);
                    history.Add(new("Transaction stream", ev.EventType, timestamp, Value: Get("calculatedValue").GetDecimal(), DueDate: date));
                }
                else
                {
                    var id = Get("settlementId").GetGuid();
                    settled.TryAdd(fee, id);
                    history.Add(new("Transaction stream", ev.EventType, timestamp, id, Get("calculatedValue").GetDecimal()));
                }
            }
            return new(true, true, due, settled, events);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return new(false, false, [], []);
        }
    }

    public static PendingAnalysis Classify(PendingFee fee, TransactionEvidence? tx, Guid settlement, DateTimeOffset now)
    {
        DateTimeOffset? due = tx?.DueDates.TryGetValue(fee.FeeId, out var date) == true ? date : null;
        string state, next;
        if (tx?.Settlements.TryGetValue(fee.FeeId, out var id) == true)
        {
            if (id == settlement)
            {
                state = "Transaction settled; settlement pending";
                next = "Check the transaction-to-settlement handler and subscription checkpoint.";
            }
            else
            {
                state = "Different settlement ID";
                next = "Verify the settlement date and ID used by the transaction settlement event.";
            }
        }
        else if (tx is null || !tx.Available || !tx.Complete)
        {
            state = "Transaction evidence incomplete";
            next = "Check transaction stream access or inspect the full stream manually.";
        }
        else if (due is null)
        {
            state = "Pending event not found on transaction";
            next = "Check the transaction-to-settlement handler and source event history.";
        }
        else if (due.Value.UtcDateTime.Date > now.UtcDateTime.Date)
        {
            state = "Due date in future";
            next = "Verify the merchant schedule and wait until the due date.";
        }
        else
        {
            state = "No transaction settlement event";
            next = "Check the settlement schedule, processing request and transaction processing logs.";
        }
        List<SupportEvent> history = [new("Settlement stream", "MerchantFeeAddedPendingSettlementEvent", fee.AddedAt, settlement, fee.Value)];
        if (tx?.Events?.TryGetValue(fee.FeeId, out var transactionEvents) == true) history.AddRange(transactionEvents);
        return new(fee.TransactionId, fee.FeeId, fee.Value, fee.AddedAt,
            Math.Max(0, (now - fee.AddedAt).TotalHours), due, state, next,
            history.OrderBy(e => e.Timestamp).ToList(), Projection: null, TransactionHistoryComplete: tx is { Available: true, Complete: true });
    }
}
