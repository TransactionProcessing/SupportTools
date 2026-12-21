# Settlement diagnostics

Standalone ASP.NET Core workspace. Requires the .NET 11 SDK.

## Run locally

```powershell
dotnet run --project SettlementDiagnostics --no-launch-profile --urls http://127.0.0.1:5187
```

Open http://127.0.0.1:5187. Demo mode shows a projection mismatch. **Simulate projection repair** changes only the in-memory demo record for that scope.

## Event replay

The live reader reads the settlement stream forwards from the beginning. It handles `SettlementCreatedForDateEvent`, `MerchantFeeAddedPendingSettlementEvent`, `MerchantFeeSettledEvent`, `SettlementProcessingStartedEvent` and `SettlementCompletedEvent`. Fees are keyed by merchant, transaction and fee ID. A settled event moves the existing fee from pending to settled. The screen shows both counts and sums, lifecycle flags and events played.

The aggregate total shown is the combined pending and settled fee count and calculated value. This matches the intended comparison to the rows returned by the processor's settlement view query, which counts and sums all returned rows despite the response names `NumberOfFeesSettled` and `ValueOfFeesSettled`. Check the deployed view definition for any filtering. Unknown events, identity mismatches, duplicate fees and orphan settlements fail the read rather than producing partial totals.

## Live configuration

Set `Diagnostics__Mode=Live` and configure these settings using environment variables or a local configuration provider. Keep credentials out of source control.

| Setting | Meaning |
| --- | --- |
| `Diagnostics__KurrentConnectionString` | KurrentDB connection string with read-only credentials |
| `Diagnostics__StreamTemplate` | Defaults to `SettlementAggregate-{settlementIdN}` |
| `Diagnostics__ReadModelConnectionString` | SQL Server read-only connection string, preferred when configured |

Stream templates support `{estate}`, `{merchant}`, `{date}`, `{settlementId}` and `{settlementIdN}`. Live estate and merchant IDs must be GUIDs. The settlement ID calculation mirrors the processor's SHA-256 based generation using the selected date at UTC midnight. The processor hashes the exact Unix timestamp supplied to it, so deployments using another time or serializer configuration need the matching identity calculation. Validate against a known settlement ID before use.

For direct SQL access, configure `Diagnostics__ReadModelConnectionString`, for example `Server=sql-host;Database=TransactionProcessorReadModel;Integrated Security=true;Encrypt=true;TrustServerCertificate=false`. Use the actual database name for your estate. The connection string can include `{estate}` in the database name if your deployment uses a matching per-estate naming convention. The processor resolves databases per estate, so verify the routing before connecting. Grant SELECT on `dbo.uvwSettlements`, `dbo.settlement` and `dbo.merchantsettlementfee` for fee-level drill-down. Queries use parameters and perform no writes. The SQL observation time is the query time.


## Pending fee investigation

The screen lists pending fees, their age since the settlement event, calculated value, and the due date from the transaction stream when available. It looks for matching transaction settlement events and highlights a different settlement ID, a future due date, a missing event, or incomplete evidence. Recommendations identify the next place to investigate. A matching transaction settlement event with a still-pending settlement fee can indicate handler lag or failure. Check the subscription checkpoint and logs.

Live analysis reads up to 50 distinct transaction streams per request and up to 2,000 events per stream, with four concurrent reads. Additional transactions and incomplete or inaccessible streams are marked as incomplete. The 24-hour warning is an age indicator, not proof that a fee is overdue. Check the merchant's schedule and time zone before taking action. The app performs no repairs on live data.

## Drill-down

Expand **Inspect supporting data** on a finding. Fee mismatches link to the paginated stream-versus-SQL comparison. Pending cases expand with **View evidence** to show relevant event timestamps, values, due dates and the SQL fee row. The comparison uses the base fee table, so joins in `uvwSettlements` can still affect the overview totals. If the base tables are inaccessible, fee-level SQL evidence is unavailable.

## Integration and safety

`GET /api/diagnostics?estate=...&merchant=...&date=yyyy-MM-dd` returns evidence, findings, recommendations and status. `DiagnosticRules` contains reusable checks and `SettlementReplay` contains the replay logic. `POST /api/demo/repair` works only in Demo mode.

Live repairs are disabled. Before integrating into HealthMonitoring, add authentication and authorization, trusted source configuration, timeouts and an approved, audited repair workflow with idempotency and verification. The app has no authentication and should be bound to localhost until secured.

## Checks

```powershell
dotnet run --project SettlementDiagnostics.Tests -p:NuGetAudit=false
```

The executable checks cover diagnostic rules, replay transitions, orphan events, zero-valued fees and demo isolation.
