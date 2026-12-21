static void Assert(bool condition, string message)
{
    if (!condition) throw new Exception(message);
}
var now = DateTimeOffset.UtcNow;
var totals = new SettlementTotals(2, 10m, now);
var healthy = DiagnosticRules.Evaluate(new("stream", totals, totals, "Snapshot"), false);
Assert(healthy.Status == "Healthy" && healthy.Issues.Count == 0, "Matching totals");
var missing = DiagnosticRules.Evaluate(new("stream", null, null, null), false);
Assert(missing.Status == "Critical" && missing.Issues.Count == 2, "Missing sources");
var mismatch = DiagnosticRules.Evaluate(new("stream", totals, new(1, 5m, now), null), false);
Assert(mismatch.Status == "Warning" && mismatch.Issues.Single().Code == "totals-mismatch", "Mismatch");
var invalid = DiagnosticRules.Evaluate(new("stream", new(0, 10m, now), totals, null), false);
Assert(invalid.Status == "Critical" && invalid.Issues.Any(i => i.Code == "invalid-aggregate"), "Invalid totals");
var demo = new DemoStore();
var date = new DateOnly(2026, 12, 19);
Assert(DiagnosticRules.Evaluate(await demo.ReadAsync("e", "m", date, default), true).Status == "Warning", "Demo initial");
demo.Repair("e", "m", date);
Assert(DiagnosticRules.Evaluate(await demo.ReadAsync("e", "m", date, default), true).Status == "Healthy", "Demo repair");
Assert(DiagnosticRules.Evaluate(await demo.ReadAsync("e", "other", date, default), true).Status == "Warning", "Scope isolation");
Console.WriteLine("All diagnostic checks passed.");

var estateId = Guid.NewGuid();
var merchantId = Guid.NewGuid();
var settlementId = Guid.NewGuid();
var transactionId = Guid.NewGuid();
var feeId = Guid.NewGuid();
var replay = new SettlementReplay(settlementId, estateId, merchantId);
void Play(string type, object payload) => replay.Play(type, System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(payload), now);
Play("SettlementCreatedForDateEvent", new { settlementId, estateId, merchantId, settlementDate = now });
Play("MerchantFeeAddedPendingSettlementEvent", new { settlementId, estateId, merchantId, transactionId, feeId, calculatedValue = 12.50m });
Assert(replay.Breakdown!.PendingCount == 1 && replay.Totals!.Value == 12.50m, "Pending fee");
Play("SettlementProcessingStartedEvent", new { settlementId, estateId, merchantId });
Play("MerchantFeeSettledEvent", new { settlementId, estateId, merchantId, transactionId, feeId, calculatedValue = 12.50m });
Assert(replay.Breakdown!.PendingCount == 0 && replay.Breakdown.SettledCount == 1 && replay.Breakdown.SettledValue == 12.50m, "Settled fee");
Play("SettlementCompletedEvent", new { settlementId, estateId, merchantId });
Assert(replay.Breakdown!.Completed && replay.Breakdown.ProcessingStarted && replay.Breakdown.EventsPlayed == 5, "Lifecycle");
Assert(replay.Totals!.Count == 1 && replay.Totals.Value == 12.50m, "Total remains constant after settlement");
var failed = false;
try { Play("MerchantFeeSettledEvent", new { settlementId, estateId, merchantId, transactionId, feeId, calculatedValue = 12.50m }); }
catch (InvalidDataException) { failed = true; }
Assert(failed, "Orphan settled event rejected");
var zeroFee = new SettlementReplay(settlementId, estateId, merchantId);
void PlayZero(string type, object payload) => zeroFee.Play(type, System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(payload), now);
PlayZero("SettlementCreatedForDateEvent", new { settlementId, estateId, merchantId, settlementDate = now });
PlayZero("MerchantFeeAddedPendingSettlementEvent", new { settlementId, estateId, merchantId, transactionId, feeId, calculatedValue = 0m });
Assert(DiagnosticRules.Evaluate(new("stream", zeroFee.Totals, zeroFee.Totals, null), false).Status == "Healthy", "Zero-valued fee");
Console.WriteLine("Settlement replay checks passed.");

var pendingFee = new PendingFee(transactionId, feeId, 12.50m, now.AddHours(-30));
var futureEvidence = new PendingFeeInvestigator.TransactionEvidence(true, true,
    new() { [feeId] = now.AddDays(1) }, new());
Assert(PendingFeeInvestigator.Classify(pendingFee, futureEvidence, settlementId, now).State == "Due date in future", "Future due date");
var dueEvidence = new PendingFeeInvestigator.TransactionEvidence(true, true,
    new() { [feeId] = now.AddDays(-1) }, new());
Assert(PendingFeeInvestigator.Classify(pendingFee, dueEvidence, settlementId, now).State == "No transaction settlement event", "Due without settlement");
var settledEvidence = new PendingFeeInvestigator.TransactionEvidence(true, true,
    new() { [feeId] = now.AddDays(-1) }, new() { [feeId] = settlementId });
Assert(PendingFeeInvestigator.Classify(pendingFee, settledEvidence, settlementId, now).State == "Transaction settled; settlement pending", "Handler lag evidence");
Assert(PendingFeeInvestigator.Classify(pendingFee, settledEvidence, Guid.NewGuid(), now).State == "Different settlement ID", "Different settlement");
Assert(PendingFeeInvestigator.Classify(pendingFee, null, settlementId, now).State == "Transaction evidence incomplete", "Unavailable evidence");
Console.WriteLine("Pending fee investigation checks passed.");

var feeEvidence = new SettlementFeeEvidence(transactionId, feeId, 12.50m, true, now.AddHours(-2), now);
var matchingRow = new FeeProjection(transactionId, feeId, 12.50m, true);
Assert(FeeComparer.Compare([feeEvidence], [matchingRow]).Single().Result == "Match", "Fee match");
Assert(FeeComparer.Compare([feeEvidence], []).Single().Result == "Missing from SQL", "Missing SQL fee");
Assert(FeeComparer.Compare([feeEvidence], [matchingRow with { IsSettled = false }]).Single().Result == "Different state or value", "Fee state mismatch");
Assert(FeeComparer.Compare([], [matchingRow]).Single().Result == "Missing from stream", "SQL-only fee");
Console.WriteLine("Fee comparison checks passed.");
