# Health Monitoring log search

The **Log Search** page at `/log-search` uses the Central Logging API from the
Health Monitoring server. It supports UTC ranges, GUID identifiers, service
discovery, typed exact-match filters, cursor paging, event details, aggregates
and bounded NDJSON export.

## Configuration

Configure these Health Monitoring settings through your deployment configuration
or secret store. Environment variables use double underscores for nesting.

| Setting | Purpose |
| --- | --- |
| `CentralLogging__BaseUrl` | HTTPS origin of Central Logging, e.g. `https://central-logging.example` |
| `CentralLogging__ApiKey` | Server-side key matching Central Logging's `LogIngestion:ApiKey` |

Log Search currently has no application-level sign-in or role requirement.
Anyone who can access Health Monitoring can search and export logs. Restrict
access at the network or hosting layer if the logs contain sensitive data.

The API key is sent only from the server over HTTPS. Redirects are disabled
for Central Logging requests. The Central Logging API currently uses the same
key for reads and ingestion, so protect it accordingly. A separate read-only
credential would require a Central Logging API change.

## Limits and behavior

- Searches use a fixed UTC range and the API's opaque next cursor. Previous
  revisits the stored cursor. Changing the page size restarts paging.
- The UI limits ranges to 31 days so summary and export work for the same
  search. The API accepts up to 500 rows per page; the UI offers 10, 20 or 50.
- Export requests at most 1,000 rows and reports the API's truncation flag.
  The server also limits downloaded export data to 16 MiB.
- Service-specific fields are discovered when a service is selected. The API
  accepts up to 10 filters combined with AND.
- Requests time out after 20 seconds. Failures show a generic message and can be
  retried. Summary failures leave the event results available.

The working application is the Health Monitoring route above.
