using System.Text.Json;
using KurrentDB.Client;
using EventStore.Client;

var builder = WebApplication.CreateBuilder(args);
builder.Services.Configure<DiagnosticOptions>(builder.Configuration.GetSection("Diagnostics"));
builder.Services.AddSingleton<DemoStore>();
builder.Services.AddSingleton<IDiagnosticSource>(sp =>
{
    var options = sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<DiagnosticOptions>>().Value;
    return options.Mode.Equals("Live", StringComparison.OrdinalIgnoreCase)
        ? ActivatorUtilities.CreateInstance<LiveSource>(sp)
        : options.Mode.Equals("Demo", StringComparison.OrdinalIgnoreCase)
            ? sp.GetRequiredService<DemoStore>()
            : throw new InvalidOperationException("Diagnostics mode must be Demo or Live.");
});
var app = builder.Build();
app.UseDefaultFiles();
app.UseStaticFiles();
app.MapGet("/api/diagnostics", async (string estate, string merchant, DateOnly date, IDiagnosticSource source, CancellationToken ct) =>
{
    if (string.IsNullOrWhiteSpace(estate) || string.IsNullOrWhiteSpace(merchant) || estate.Length > 100 || merchant.Length > 100)
        return Results.BadRequest(new { error = "Estate and merchant are required and must be at most 100 characters." });
    try
    {
        var evidence = await source.ReadAsync(estate, merchant, date, ct);
        return Results.Ok(DiagnosticRules.Evaluate(evidence, source is DemoStore));
    }
    catch (Exception ex) when (!ct.IsCancellationRequested)
    {
        app.Logger.LogWarning(ex, "Settlement diagnostic read failed");
        return Results.Problem("Unable to read diagnostic sources. Check server configuration and connectivity.", statusCode: 503);
    }
});
app.MapPost("/api/demo/repair", async (RepairRequest request, IDiagnosticSource source, CancellationToken ct) =>
{
    if (source is not DemoStore demo) return Results.StatusCode(403);
    if (string.IsNullOrWhiteSpace(request.Estate) || string.IsNullOrWhiteSpace(request.Merchant)) return Results.BadRequest();
    demo.Repair(request.Estate, request.Merchant, request.Date);
    var evidence = await demo.ReadAsync(request.Estate, request.Merchant, request.Date, ct);
    return Results.Ok(DiagnosticRules.Evaluate(evidence, true));
});
app.Run();

public sealed class DiagnosticOptions
{
    public string Mode { get; set; } = "Demo";
    public string StreamTemplate { get; set; } = "";
    public string ReadModelConnectionString { get; set; } = "";
    public string KurrentConnectionString { get; set; } = "";
}
public record SettlementTotals(
    [property: System.Text.Json.Serialization.JsonRequired] long Count,
    [property: System.Text.Json.Serialization.JsonRequired] decimal Value,
    [property: System.Text.Json.Serialization.JsonRequired] DateTimeOffset UpdatedAt);
public record FeeBreakdown(Guid SettlementId, long PendingCount, decimal PendingValue, long SettledCount, decimal SettledValue, bool ProcessingStarted, bool Completed, long EventsPlayed);
public record FeeComparisonSummary(int Total, int Differences, IReadOnlyList<FeeComparison> Cases);
public record Evidence(string StreamName, SettlementTotals? Aggregate, SettlementTotals? ReadModel, string? EventType,
    FeeBreakdown? Breakdown = null, IReadOnlyList<PendingAnalysis>? PendingAnalysis = null, FeeComparisonSummary? FeeComparison = null);
public record RepairRequest(string Estate, string Merchant, DateOnly Date);
public record Issue(string Code, string Severity, string Title, string Detail, string Recommendation);
public record Diagnosis(Evidence Evidence, IReadOnlyList<Issue> Issues, string Status, bool Demo, DateTimeOffset CheckedAt);

public static class DiagnosticRules
{
    public static Diagnosis Evaluate(Evidence evidence, bool demo)
    {
        List<Issue> issues = [];
        var a = evidence.Aggregate;
        var r = evidence.ReadModel;
        if (a is null) issues.Add(new("aggregate-missing", "Critical", "Aggregate stream missing",
            "No settlement events were found in the configured stream.", "Verify the settlement ID, stream retention and event publication."));
        if (r is null) issues.Add(new("read-model-missing", "Warning", "Read model missing",
            "The read model returned no settlement record.", "Check the projection subscription and checkpoint. Rebuild or replay through the approved projection procedure if needed."));
        if (a is not null && (a.Count < 0 || (a.Count == 0 && a.Value != 0)))
            issues.Add(new("invalid-aggregate", "Critical", "Inconsistent aggregate totals",
                "The aggregate count and value are inconsistent.", "Inspect the source events and reconciliation totals before submitting settlement."));
        if (r is not null && (r.Count < 0 || (r.Count == 0 && r.Value != 0)))
            issues.Add(new("invalid-read-model", "Warning", "Inconsistent read model totals",
                "The read model count and value are inconsistent.", "Inspect projection handling and verify the source events before replaying."));
        if (a is not null && r is not null && (a.Count != r.Count || a.Value != r.Value))
            issues.Add(new("totals-mismatch", "Warning", "Aggregate and read model differ",
                $"Count difference {a.Count - r.Count}; value difference {a.Value - r.Value:0.00}.",
                "Check projection lag and its checkpoint. If caught up, investigate failed events and use the approved replay procedure."));
        if (evidence.Breakdown is { ProcessingStarted: true, Completed: false, PendingCount: > 0 })
            issues.Add(new("processing-pending", "Warning", "Processing has pending fees",
                "Processing started and some fees remain pending.", "Check transaction settlement events and processing logs. Confirm the merchant schedule before retrying."));
        if (evidence.PendingAnalysis is { } pending && pending.Any(p => p.State == "Transaction settled; settlement pending"))
            issues.Add(new("transaction-settled", "Warning", "Transaction settlement not reflected",
                "A matching transaction settlement event exists for one or more pending fees.",
                "Check the transaction-to-settlement subscription and its checkpoint or failures before retrying the handler."));
        if (evidence.PendingAnalysis is { } aged && aged.Any(p => p.AgeHours >= 24))
            issues.Add(new("aged-pending", "Warning", "Aged pending fees",
                "One or more fees have been pending for at least 24 hours.",
                "Check the merchant settlement schedule and due date. Review processing logs for overdue fees."));
        if (evidence.Breakdown is { Completed: true, PendingCount: > 0 })
            issues.Add(new("completed-pending", "Warning", "Completed settlement contains pending fees",
                "The completion flag is set while fees remain pending.",
                "Check whether the merchant uses immediate settlement or manual completion, then inspect the pending transaction events."));
        if (evidence.FeeComparison is { Differences: > 0 } comparison)
            issues.Add(new("fee-row-mismatch", "Warning", "Fee rows differ",
                $"{comparison.Differences} fee rows differ between the stream and the SQL base table.",
                "Inspect the fee comparisons and check the read-model subscription and event handling logs."));
        return new(evidence, issues, issues.Any(i => i.Severity == "Critical") ? "Critical" : issues.Count > 0 ? "Warning" : "Healthy", demo, DateTimeOffset.UtcNow);
    }
}
public interface IDiagnosticSource
{
    Task<Evidence> ReadAsync(string estate, string merchant, DateOnly date, CancellationToken ct);
}
public sealed class DemoStore : IDiagnosticSource
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> repaired = new();
    private static string Key(string e, string m, DateOnly d) => $"{e}/{m}/{d:yyyy-MM-dd}";
    public Task<Evidence> ReadAsync(string estate, string merchant, DateOnly date, CancellationToken ct)
    {
        var fixedProjection = repaired.ContainsKey(Key(estate, merchant, date));
        var now = DateTimeOffset.UtcNow;
        PendingAnalysis[] pending =
        [
                new(Guid.Parse("11111111-1111-1111-1111-111111111111"), Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa"), 500m,
                    now.AddHours(-3), 3, now.AddHours(-1), "No transaction settlement event", "Check the settlement schedule, processing request and transaction processing logs."),
                new(Guid.Parse("22222222-2222-2222-2222-222222222222"), Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb"), 500m,
                    now.AddHours(-2), 2, now.AddDays(1), "Due date in future", "Verify the merchant schedule and wait until the due date."),
                new(Guid.Parse("33333333-3333-3333-3333-333333333333"), Guid.Parse("cccccccc-cccc-cccc-cccc-cccccccccccc"), 250m,
                    now.AddHours(-2), 2, now.AddDays(1), "Due date in future", "Verify the merchant schedule and wait until the due date."),
                new(Guid.Parse("44444444-4444-4444-4444-444444444444"), Guid.Parse("dddddddd-dddd-dddd-dddd-dddddddddddd"), 250m,
                    now.AddHours(-1), 1, now.AddDays(1), "Due date in future", "Verify the merchant schedule and wait until the due date.")
        ];
        pending = pending.Select(f => f with
        {
            Events = [new("Settlement stream", "MerchantFeeAddedPendingSettlementEvent", f.AddedAt, Guid.Empty, f.Value),
                new("Transaction stream", "MerchantFeePendingSettlementAddedToTransactionEvent", f.AddedAt.AddSeconds(-1), Value: f.Value, DueDate: f.DueDate)],
            TransactionHistoryComplete = true,
            ProjectionAvailable = true,
            Projection = fixedProjection ? new(f.TransactionId, f.FeeId, f.Value, false) : null
        }).ToArray();
        List<FeeComparison> cases = [];
        for (var i = 0; i < 124; i++)
        {
            var transaction = new Guid(i + 1, 0, 0, new byte[8]);
            var fee = new Guid(i + 1001, 0, 0, new byte[8]);
            var value = i == 123 ? 625m : 375m;
            cases.Add(new(transaction, fee, "Match", new(transaction, fee, value, true, now.AddDays(-1), now.AddHours(-8)),
                new(transaction, fee, value, true)));
        }
        foreach (var fee in pending)
            cases.Add(new(fee.TransactionId, fee.FeeId, fixedProjection ? "Match" : "Missing from SQL",
                new(fee.TransactionId, fee.FeeId, fee.Value, false, fee.AddedAt, null),
                fixedProjection ? new(fee.TransactionId, fee.FeeId, fee.Value, false) : null));
        return Task.FromResult(new Evidence($"settlement-{estate}-{merchant}-{date:yyyy-MM-dd}",
            new(128, 48250.00m, now.AddMinutes(-8)),
            new(fixedProjection ? 128 : 124, fixedProjection ? 48250.00m : 46750.00m, now.AddMinutes(fixedProjection ? -1 : -14)),
            "MerchantFeeAddedPendingSettlementEvent", new FeeBreakdown(Guid.Empty, 4, 1500m, 124, 46750m, false, false, 254),
            pending, new(128, fixedProjection ? 0 : 4, cases.OrderBy(c => c.Result == "Match").ToList())));
    }
    public void Repair(string estate, string merchant, DateOnly date) => repaired[Key(estate, merchant, date)] = true;
}
public sealed class LiveSource : IDiagnosticSource, IDisposable
{
    private readonly DiagnosticOptions options;
    private readonly KurrentDBClient client;
    public LiveSource(Microsoft.Extensions.Options.IOptions<DiagnosticOptions> config)
    {
        options = config.Value;
        if (string.IsNullOrWhiteSpace(options.StreamTemplate) ||
            string.IsNullOrWhiteSpace(options.ReadModelConnectionString) ||
            string.IsNullOrWhiteSpace(options.KurrentConnectionString))
            throw new InvalidOperationException("Live diagnostics configuration is incomplete.");
        client = new KurrentDBClient(KurrentDBClientSettings.Create(options.KurrentConnectionString));
    }
    private static string Expand(string template, string estate, string merchant, DateOnly date, Guid id) =>
        template.Replace("{estate}", Uri.EscapeDataString(estate)).Replace("{merchant}", Uri.EscapeDataString(merchant))
            .Replace("{date}", date.ToString("yyyy-MM-dd")).Replace("{settlementId}", id.ToString())
            .Replace("{settlementIdN}", id.ToString("N"));
    public async Task<Evidence> ReadAsync(string estate, string merchant, DateOnly date, CancellationToken ct)
    {
        var id = SettlementIdentity.Generate(Guid.Parse(estate), Guid.Parse(merchant), date);
        var stream = Expand(options.StreamTemplate, estate, merchant, date, id);
        var replay = new SettlementReplay(id, Guid.Parse(estate), Guid.Parse(merchant));
        string? eventType = null;
        var read = client.ReadStreamAsync(Direction.Forwards, stream, StreamPosition.Start, cancellationToken: ct);
        if (await read.ReadState == ReadState.StreamNotFound) { }
        else
        {
            await foreach (var item in read.WithCancellation(ct))
            {
                var resolved = item.Event;
                eventType = resolved.EventType;
                replay.Play(eventType, resolved.Data, new DateTimeOffset(resolved.Created.ToUniversalTime()));
            }
        }
        var connectionString = options.ReadModelConnectionString.Replace("{estate}", Guid.Parse(estate).ToString());
        var model = await SettlementSqlReader.ReadAsync(connectionString, Guid.Parse(estate), Guid.Parse(merchant), id, ct);
        var pendingFees = replay.PendingFees;
        IReadOnlyList<FeeProjection>? projections = [];
        try { projections = await SettlementSqlReader.ReadFeesAsync(connectionString, Guid.Parse(estate), Guid.Parse(merchant), id, ct); }
        catch (Microsoft.Data.SqlClient.SqlException) when (!ct.IsCancellationRequested) { projections = null; }
        var pending = await PendingFeeInvestigator.AnalyzeAsync(client, pendingFees, Guid.Parse(estate), Guid.Parse(merchant), id, projections, ct);
        FeeComparisonSummary? comparison = null;
        if (projections is not null)
        {
            var cases = FeeComparer.Compare(replay.FeeHistory, projections);
            comparison = new(cases.Count, cases.Count(c => c.Result != "Match"), cases);
        }
        return new(stream, replay.Totals, model, eventType, replay.Breakdown, pending, comparison);
    }
    public void Dispose() => client.Dispose();
}
