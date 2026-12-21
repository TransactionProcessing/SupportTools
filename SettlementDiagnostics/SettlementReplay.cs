using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

public static class SettlementIdentity
{
    // Mirrors GenerateSettlementId and the processor's default serializer for a UTC midnight date.
    public static Guid Generate(Guid estateId, Guid merchantId, DateOnly date)
    {
        var seconds = new DateTimeOffset(date.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero).ToUnixTimeSeconds();
        var json = JsonSerializer.Serialize(new { estateId, merchantId, timeInMilliseconds = seconds },
            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower, WriteIndented = true,
                DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault });
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(json));
        return new Guid(hash.AsSpan(16, 16));
    }
}

public sealed class SettlementReplay(Guid settlementId, Guid estateId, Guid merchantId)
{
    private readonly Dictionary<(Guid Merchant, Guid Transaction, Guid Fee), decimal> pending = [];
    private readonly Dictionary<(Guid Merchant, Guid Transaction, Guid Fee), decimal> settled = [];
    private readonly Dictionary<(Guid Merchant, Guid Transaction, Guid Fee), DateTimeOffset> pendingSince = [];
    private readonly Dictionary<(Guid Merchant, Guid Transaction, Guid Fee), SettlementFeeEvidence> feeHistory = [];
    public IReadOnlyList<SettlementFeeEvidence> FeeHistory => feeHistory.Values.ToList();
    private bool created, started, completed;
    private long events;
    private DateTimeOffset lastTime;
    public SettlementTotals? Totals => !created ? null : new(pending.Count + settled.Count,
        pending.Values.Sum() + settled.Values.Sum(), lastTime);
    public FeeBreakdown? Breakdown => !created ? null : new(settlementId, pending.Count, pending.Values.Sum(),
        settled.Count, settled.Values.Sum(), started, completed, events);
    public IReadOnlyList<PendingFee> PendingFees => pending.Select(p =>
        new PendingFee(p.Key.Transaction, p.Key.Fee, p.Value, pendingSince[p.Key])).ToList();

    public void Play(string type, ReadOnlyMemory<byte> data, DateTimeOffset timestamp)
    {
        using var document = JsonDocument.Parse(data);
        var root = document.RootElement;
        JsonElement Property(string name)
        {
            foreach (var property in root.EnumerateObject())
                if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase)) return property.Value;
            throw new InvalidDataException($"Missing event property {name}.");
        }
        Guid Id(string name) => Property(name).GetGuid();
        if (Id("settlementId") != settlementId || Id("estateId") != estateId || Id("merchantId") != merchantId)
            throw new InvalidDataException("Settlement event identity does not match the requested scope.");
        if (type != "SettlementCreatedForDateEvent" && !created)
            throw new InvalidDataException("Settlement event precedes creation.");
        switch (type)
        {
            case "SettlementCreatedForDateEvent":
                if (created) throw new InvalidDataException("Duplicate settlement creation.");
                _ = Property("settlementDate").GetDateTimeOffset();
                created = true;
                break;
            case "SettlementProcessingStartedEvent":
                started = true;
                break;
            case "SettlementCompletedEvent":
                completed = true;
                break;
            case "MerchantFeeAddedPendingSettlementEvent":
            {
                var key = (Id("merchantId"), Id("transactionId"), Id("feeId"));
                if (pending.ContainsKey(key) || settled.ContainsKey(key))
                    throw new InvalidDataException("Duplicate settlement fee.");
                pending.Add(key, Property("calculatedValue").GetDecimal());
                pendingSince.Add(key, timestamp);
                feeHistory.Add(key, new(key.Item2, key.Item3, pending[key], false, timestamp, null));
                break;
            }
            case "MerchantFeeSettledEvent":
            {
                var key = (Id("merchantId"), Id("transactionId"), Id("feeId"));
                var value = Property("calculatedValue").GetDecimal();
                if (!pending.Remove(key))
                    throw new InvalidDataException("Settled fee has no matching pending fee.");
                pendingSince.Remove(key);
                settled.Add(key, value);
                feeHistory[key] = feeHistory[key] with { Value = value, IsSettled = true, SettledAt = timestamp };
                break;
            }
            default:
                throw new InvalidDataException($"Unsupported settlement event type {type}.");
        }
        events++;
        lastTime = timestamp;
    }
}

public record SettlementFeeEvidence(Guid TransactionId, Guid FeeId, decimal Value, bool IsSettled,
    DateTimeOffset AddedAt, DateTimeOffset? SettledAt);
public record FeeComparison(Guid TransactionId, Guid FeeId, string Result,
    SettlementFeeEvidence? Aggregate, FeeProjection? Sql);

public static class FeeComparer
{
    public static IReadOnlyList<FeeComparison> Compare(IReadOnlyList<SettlementFeeEvidence> aggregate,
        IReadOnlyList<FeeProjection> sql)
    {
        var remaining = sql.ToDictionary(p => (p.TransactionId, p.FeeId));
        List<FeeComparison> cases = [];
        foreach (var fee in aggregate)
        {
            remaining.Remove((fee.TransactionId, fee.FeeId), out var row);
            var result = row is null ? "Missing from SQL" :
                row.IsSettled != fee.IsSettled || row.CalculatedValue != fee.Value ? "Different state or value" : "Match";
            cases.Add(new(fee.TransactionId, fee.FeeId, result, fee, row));
        }
        cases.AddRange(remaining.Values.Select(row => new FeeComparison(row.TransactionId, row.FeeId, "Missing from stream", null, row)));
        return cases.OrderBy(c => c.Result == "Match").ThenBy(c => c.TransactionId).ToList();
    }
}
