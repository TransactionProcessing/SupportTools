# SupportTools HTTPS rollout

This rollout enables HTTPS listeners for CentralLogging API, HealthMonitoring, MerchantFileProcessor, and MerchantPos. CentralLogging Forwarder remains a worker and sends ingestion requests to the API over HTTPS. Client-only applications and scheduled callers, including `ScheduledTasks/DailySupportCheck`, are outside this rollout and must trust the issuing CA and use HTTPS before the target hosts stop accepting HTTP.

## Certificates and deployment configuration

The four hosts use `TransactionProcessing.CertificateDefaults` version `2026.12.5`. Each reads its certificate from the host environment variables `ServiceOptions__KestrelOptions__Path` and `ServiceOptions__KestrelOptions__Password`; these map to `ServiceOptions:KestrelOptions:Path` and `Password`. The PFX must contain exactly one certificate with its private key and the required intermediate certificates. Its DNS names must match the URLs clients use. Do not put the root CA in the served chain.

For development and staging, issue certificates from the shared Development CA and install that CA root in each caller's OS trust store. Use the existing production PKI in production. Keep certificate files outside source control, readable only by the Windows service identity, SYSTEM, and administrators. The deployment workflows do not copy certificate details; configure the two variables at machine scope on each deployment server so the Windows services inherit them when they start. The Windows services created by these workflows run as LocalSystem unless the service account is changed separately.

The HealthMonitoring Docker container has its own trust store. Install the appropriate Development CA or production PKI root inside that container before relying on HTTPS calls from it; the host machine's trust store is not automatically shared with the container.

Configure these environment variables on each development, staging, and production deployment server:

| Host | Environment variables |
|---|---|
| All four hosts | `ServiceOptions__KestrelOptions__Path`, `ServiceOptions__KestrelOptions__Password` |

The path must be an absolute path to a PFX accessible by the service identity. Existing service ports are retained: CentralLogging API `7100`, HealthMonitoring `9620`, MerchantFileProcessor `9601`, and MerchantPos `9600`. The workflow bindings and health probes use HTTPS. CentralLogging API binds HTTPS on all interfaces. Set `CentralLogging__HttpsPort` to override port 7100; its explicit Kestrel listener takes precedence over URL-based bindings.

For local runs, create a trusted localhost development certificate and configure the two Kestrel environment variables in the shell before starting the host. Example:

```powershell
$env:LOCAL_CERTIFICATE_PASSWORD = 'choose-a-local-password'
dotnet dev-certs https -ep "$env:LOCALAPPDATA\TransactionProcessing\localhost.pfx" -p $env:LOCAL_CERTIFICATE_PASSWORD
dotnet dev-certs https --trust
$env:ServiceOptions__KestrelOptions__Path = "$env:LOCALAPPDATA\TransactionProcessing\localhost.pfx"
$env:ServiceOptions__KestrelOptions__Password = $env:LOCAL_CERTIFICATE_PASSWORD
```

## Outgoing URL and database updates

The service URL settings identified for this rollout are:

| Caller | Setting | Storage and update |
|---|---|---|
| CentralLogging Forwarder | `LogForwarder:Endpoint` | `CentralLogging.Forwarder/appsettings.json` defaults to `https://localhost:7100/api/logs`. Deployment normalizes the shared `appsettings.local.json` value or `CENTRAL_LOGGING_ENDPOINT` to HTTPS and persists it in the shared file. |
| HealthMonitoring | `MonitoredService.HealthUrl` | SQL Server table `MonitoredServices`. HTTPS registrations from MerchantFileProcessor and MerchantPos upsert their service URLs. Audit other rows and change their HealthUrl through the HealthMonitoring UI or an approved database update. |
| HealthMonitoring KurrentDB version lookup | `MonitoredService.ConnectionString` | SQL Server table `MonitoredServices`. The version lookup derives `/info` using the connection string's `tls` setting. Set `tls=true` only for KurrentDB endpoints configured to serve TLS, and ensure the HealthMonitoring host trusts their issuing CA. |
| MerchantFileProcessor | `ApiConfiguration:SecurityService`, `TransactionProcessorApi`, `FileProcessorApi` | Appsettings and environment overrides; no database. Set the deployment/local environment URLs to HTTPS and verify hostnames and trust. |
| MerchantFileProcessor | `HealthMonitoring:MonitoringServerUrl`, `HealthMonitoring:Service:HealthUrl` | Appsettings/environment; no database for configuration. Registration upserts the health URL into HealthMonitoring SQL. |
| MerchantPos | `ApiConfiguration:SecurityService`, `TransactionProcessorACL`, `TransactionProcessorApi`, `TestHost` | Defaults in appsettings and the persisted settings snapshot in the SQLite DB selected by `ConnectionStrings:SettingsDb`. Startup upgrades existing saved `http://` API URLs to `https://` and persists the snapshot. |
| MerchantPos | `HealthMonitoring:MonitoringServerUrl`, `HealthMonitoring:Service:HealthUrl` | Appsettings/environment; registration upserts the health URL into HealthMonitoring SQL. |

`IgnoreCertificateErrors` remains `false`. The HealthMonitoring database contains existing service records that may belong to applications outside SupportTools. Review them before changing any data. A safe inventory query that does not expose database connection strings is:

```sql
SELECT ServiceId, Name, MonitorType, HealthUrl, IgnoreCertificateErrors
FROM dbo.MonitoredServices
WHERE HealthUrl IS NOT NULL;
```

For KurrentDB records, identify affected service IDs in the HealthMonitoring UI and inspect/update each `ConnectionString` securely; do not export connection strings because they may contain credentials. Confirm each KurrentDB endpoint supports TLS before setting `tls=true`. MerchantPos migration is automatic at startup; check `/api/settings` or the Settings page after startup to confirm its stored URLs are HTTPS.

## Cutover and verification

1. Install each environment's CA root in its caller trust stores, then deploy certificates and the HTTPS listeners.
2. Deploy HealthMonitoring and wait for it to become healthy before starting MerchantFileProcessor and MerchantPos, so their startup registrations can upsert HTTPS HealthUrl values into SQL. If a registration attempt fails, register the service again after HealthMonitoring is available.
3. Update external callers and URL settings to HTTPS. In SupportTools this includes the Forwarder endpoint, appsettings/environment overrides, and MerchantPos SQLite settings. Update HealthMonitoring SQL records for other callers only after confirming their HTTPS readiness.
4. Confirm each host starts with its configured certificate and responds on its HTTPS health endpoint: CentralLogging API `/health/ready`, HealthMonitoring `/health`, MerchantFileProcessor `/healthui`, and MerchantPos `/healthui`.
5. Confirm plain HTTP requests fail, HTTPS requests with trusted roots and matching hostnames succeed, and untrusted roots or hostname mismatches fail.
6. Confirm Forwarder ingestion, MerchantPos/MerchantFileProcessor API calls, HealthMonitoring health polls, and KurrentDB `/info` requests succeed over HTTPS. Check service registrations and the MerchantPos SQLite settings after first startup.

An invalid or missing certificate prevents host startup.

## Certificate rotation

HealthMonitoring, MerchantFileProcessor and MerchantPos enable `ServiceOptions:KestrelOptions:ReloadEnabled` in their appsettings. They check for a replacement during the final hour of the active certificate's validity. Live rotation requires `TransactionProcessing.CertificateDefaults` version `2026.12.5` or later.

CentralLogging API obtains its configuration from the Configuration Service. Supply the following keys for that service there when enabling rotation:

| Key | Value |
|---|---|
| `ServiceOptions:KestrelOptions:ReloadEnabled` | `true` |
| `ServiceOptions:KestrelOptions:ReloadBeforeExpiry` | `01:00:00` |

CentralLogging Forwarder is a client and requires no server certificate rotation settings.

After deploying the rotation-enabled package, atomically replace the PFX at its configured path. Keep the password unchanged unless the configuration provider can refresh the password in the running process. The shared package checks every five seconds within the expiry window, retaining the active certificate if the replacement is unavailable or invalid. New TLS handshakes use the accepted replacement. Existing connections continue using their established TLS session. Monitor reload warnings and expiry, and restart the service if a valid replacement cannot be loaded before expiry.

Rotation applies to the shared Kestrel HTTPS defaults over HTTP/1.1 and HTTP/2. HTTP/3 and explicitly configured endpoint certificates require separate consideration.
