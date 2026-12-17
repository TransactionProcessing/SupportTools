# Daily Support Check

`Invoke-DailySupportCheck.ps1` is a PowerShell template for a daily operational support run. It executes independent checks, reads operational settings from JSON, writes a structured JSON report and a readable HTML report, and posts the check results to the Health Monitoring API when enabled.

## Smallstep CA monitoring

Four optional checks report CA HTTPS health, local Windows service state, certificate expiry and renewal task/log outcomes. They use the normal report and API delivery paths. All four are disabled in the shared configuration until the monitoring host and targets are selected. Enable the applicable sections in `daily-support-check.local.json`, for example:

```json
{
  "SmallstepCaHealth": {
    "Enabled": true,
    "Url": "https://192.168.1.175:8000/health",
    "TimeoutSeconds": 10
  },
  "SmallstepCaService": {
    "Enabled": true,
    "ServiceName": "StepCaDevelopment"
  },
  "SmallstepCertificateExpiry": {
    "Enabled": true,
    "WarningHours": 12,
    "CriticalHours": 4,
    "TimeoutSeconds": 10,
    "CertificatePaths": ["C:\\ProgramData\\TransactionProcessing\\Certificates\\Development\\server.crt"],
    "Endpoints": ["https://192.168.1.86:8001/health"]
  },
  "SmallstepCertificateRenewal": {
    "Enabled": true,
    "Targets": [{
      "TaskName": "Development CA Certificate Renewal",
      "TaskPath": "\\",
      "LogPath": "C:\\ProgramData\\TransactionProcessing\\Certificates\\Development\\renewal.log",
      "MaxLastRunAgeMinutes": 30
    }]
  }
}
```

Replace example addresses, paths and task names with deployed values. Relative certificate and log paths resolve beside the configuration file. Enable the service check only on the CA host. Task and file checks also operate on the monitoring host. For other hosts, run checks there or use a separately approved monitoring mechanism. The task identity needs permission to read the public certificate, task status and renewal log. Never configure private key or password paths.

HTTPS probes validate the chain and hostname using the host trust store. Install the independently verified development root in that store before running. CA health requires a successful response with `status: ok`. Expiry checks read public PEM certificates or the live TLS certificate, and report a warning at 12 hours or less and a failure at 4 hours or less, including expired certificates. The live endpoint can reveal a service that has not loaded a renewed certificate. An invalid live certificate fails the TLS handshake, so configure the public PEM file as well when expiry details are needed during a trust failure.

Renewal checks inspect the local task state, last result and optional maximum run age. They recognize the latest success or failure marker in the last 200 lines of the SharedConfiguration renewal log. A subsequent successful renewal clears a previous log failure. Missing logs or logs without a recognized outcome produce a warning unless another failure is present. Log contents are not copied into reports. Check task history, the protected renewal log, CA connectivity, ACME challenge routing and service certificate reload when investigating failures.

These checks only report. They do not restart services, renew certificates or change trust. Daily execution can miss short outages and is insufficient as the sole alerting mechanism for 24-hour certificates. Use more frequent independently scheduled monitoring where required. Verify the CA endpoint, task permissions, log format and live certificate from the actual Windows monitoring host before relying on alerts.

## Run it interactively

From the repository root:

```powershell
pwsh -NoProfile -File .\ScheduledTasks\DailySupportCheck\Invoke-DailySupportCheck.ps1
```

Choose an output directory, configuration file, or subset of checks:

```powershell
pwsh -NoProfile -File .\ScheduledTasks\DailySupportCheck\Invoke-DailySupportCheck.ps1 `
    -OutputPath 'C:\SupportReports\Daily' `
    -ConfigPath 'C:\SupportConfig\daily-support-check.json' `
    -CheckName 'PowerShell Runtime', 'Report Output Directory'
```

Use `-PassThru` when calling the script from another PowerShell script and you need the report object. Use `-Strict` when warnings should produce a non-zero process exit code. Failed checks always produce a non-zero exit code.

The default configuration file is `daily-support-check.json` beside the script:

```json
{
  "DiskSpace": {
    "Enabled": true,
    "DefaultMinimumFreePercent": 15,
    "DriveOverrides": {
      "C:": 10,
      "D:": 20
    }
  },
  "ServerStatusApi": {
    "Enabled": true,
    "BaseUrl": "http://localhost:9620",
    "SupportChecksPath": "/api/servers/{serverName}/support-checks",
    "ServerName": "",
    "TimeoutSeconds": 30
  },
  "HealthMonitoring": {
    "Enabled": true,
    "BaseUrl": "http://localhost:9620",
    "ServicesPath": "/api/services",
    "TimeoutSeconds": 10
  },
  "SubscriptionService": {
    "Enabled": true,
    "BaseUrl": "http://localhost:8080",
    "StatusPath": "/subscriptions/status",
    "TimeoutSeconds": 10
  },
  "KurrentDbProjections": {
    "Enabled": true,
    "Debug": false,
    "BaseUrl": "http://localhost:2113",
    "ProjectionsPath": "/projections/any",
    "ProjectionNames": [
      "MerchantBalanceProjection"
    ],
    "TimeoutSeconds": 10
  },
  "ScheduledTasks": {
    "Enabled": true,
    "Tasks": [
      {
        "Name": "Daily Settlement",
        "Path": "\\",
        "ExpectedRunIntervalMinutes": 1440
      },
      {
        "Name": "Replay Parked Queue",
        "Path": "\\",
        "ExpectedRunIntervalMinutes": 1440
      },
      {
        "Name": "Scavenge",
        "Path": "\\",
        "ExpectedRunIntervalMinutes": 10080
      }
    ]
  },
  "KurrentDbWriteActivity": {
    "Enabled": true,
    "BaseUrl": "http://localhost:2113",
    "KurrentDbClientAssemblyPath": ".\\KurrentDbClient\\SupportTools.KurrentDbClient.dll",
    "Streams": [
      {
        "Name": "$idx-ce-TransactionAggregate",
        "EventCount": 10,
        "MaxLatestEventAgeMinutes": 15
      }
    ]
  }
}
```

If `daily-support-check.local.json` exists beside the base configuration, it is loaded automatically after the base file and its values override or extend the base configuration. Use this ignored local file for machine-specific settings and secrets. A starter example is provided as `daily-support-check.local.example.json`; copy it to `daily-support-check.local.json` and replace the placeholder values locally. The local file is excluded from source control.

`ReportRetentionDays` controls how long generated JSON and HTML reports are kept. It defaults to `7` and only matching `daily-support-check-*` report files are removed. `DefaultMinimumFreePercent` is the minimum free-space percentage applied to every filesystem drive. An entry in `DriveOverrides` replaces that threshold for the matching drive. Low free space produces a `Warning`; a configuration or inspection error produces a `Failed` result.

The `HealthMonitoring` check calls the configured services endpoint. All services must be `Healthy` for the check to pass. `Degraded` produces a `Warning`; `Unhealthy`, `Unknown`, an empty response, or an unavailable endpoint produces a `Failed` result, except that an empty service list is reported as a warning because the endpoint responded but has nothing registered.

The `Subscription Service` check calls the configured subscription status endpoint. It fails when any subscription is not running, warns when parked messages exist, and passes when all subscriptions are running with no parked messages. The report includes subscription ID, tag, running state, health, parked-event count, operational reason, and runtime failure reason.

The `KurrentDB Projections` check calls the configured `/projections/any` endpoint and checks only the names in `ProjectionNames`. It passes when every selected projection is `Running` and fails when a selected projection is missing or has another status. Set `Debug` to `true` to include the raw API payload in the report details; it is `false` by default. Authentication is optional for insecure development instances. For secured instances, add `Username` and `PasswordEnvironmentVariable`; the password is read from that environment variable and is not stored in JSON. The check is disabled by default until the projection names have been configured.

The `Scheduled Tasks` check uses `Get-ScheduledTask` and `Get-ScheduledTaskInfo` to inspect only the configured tasks. It fails for missing, disabled, failed, overdue, or stale tasks, and reports the task state, last result, last run, next run, and failure reason. `ExpectedRunIntervalMinutes` determines how old the last run may be; the older `MaxLastRunAgeHours` property remains supported for compatibility. The current example checks `Daily Settlement` and `Replay Parked Queue` every 24 hours, and `Scavenge` every 7 days.

The `KurrentDB Write Activity` check reads the latest events backwards from `$all` using a secondary-index prefix filter for each configured index. It reports the event IDs, event types, and timestamps for each index. Each index passes when recent events are found, warns when fewer than its `EventCount` are available, and fails when no events are returned, the query is unavailable, or its latest event is older than its `MaxLatestEventAgeMinutes`. The overall check fails if any index fails and warns if one or more indexes warn. `KurrentDbClientAssemblyPath` points to the packaged `SupportTools.KurrentDbClient.dll` helper and is resolved relative to the configuration file when relative. The helper owns the KurrentDB client dependency so the check does not depend on `StreamManagementTool`. The check is disabled by default until the correct secondary indexes have been configured. For compatibility, the older single-stream properties (`StreamName`, `EventCount`, and `MaxLatestEventAgeMinutes`) are also accepted.

The default template checks are:

1. `PowerShell Runtime`
2. `Report Output Directory`
3. `Disk Space`
4. `HealthMonitoring`
5. `Subscription Service`
6. `KurrentDB Projections`
7. `Scheduled Tasks`
8. `KurrentDB Write Activity`
9. `Template Configuration`

Replace or extend these with checks that are meaningful for the target environment. Set `DiskSpace.Enabled` to `false` when disk-space monitoring is not required for a particular host.

## Output

Each run writes timestamped files to the selected output directory:

- `.json`: structured run metadata, overall status, counts, and check results.
- `.html`: an operator-friendly report suitable for attaching to a message.

Each check returns:

```text
Name, Status, Summary, Details, StartedAt, CompletedAt, DurationMs, Error
```

`Status` is one of `Passed`, `Warning`, or `Failed`. Overall status uses the same precedence: `Failed`, then `Warning`, then `Passed`.

## Add a real check

Add a function that accepts the shared context and returns `New-CheckResult`:

```powershell
function Test-QueueBacklog {
    param([object] $Context)

    $backlog = Get-YourBacklogCount
    if ($backlog -gt 100) {
        return New-CheckResult -Name 'Queue Backlog' -Status Warning `
            -Summary "Backlog is $backlog" -Details @{ Backlog = $backlog }
    }

    New-CheckResult -Name 'Queue Backlog' -Status Passed `
        -Summary "Backlog is $backlog" -Details @{ Backlog = $backlog }
}
```

Register it in `Get-SupportCheckDefinitions` in the desired execution order:

```powershell
[pscustomobject]@{ Name = 'Queue Backlog'; Action = ${function:Test-QueueBacklog} }
```

Add a focused Pester test for the check, especially for its warning and failure thresholds. A check that throws is automatically converted to `Failed`, and later checks still run.

## Schedule it

The deployment workflows install PowerShell 7.7 under `C:\Program Files\PowerShell\7.7` before registering the scheduled tasks. For a manual installation, extract the official Windows x64 PowerShell 7.7 ZIP to that directory before importing the task definition.

For Windows Task Scheduler, use an action similar to:

```text
Program:  C:\Program Files\PowerShell\7.7\pwsh.exe
Arguments: -NoProfile -File "G:\Git\TransactionProcessing\SupportTools\ScheduledTasks\DailySupportCheck\Invoke-DailySupportCheck.ps1" -OutputPath "C:\SupportReports\Daily" -ConfigPath "C:\SupportConfig\daily-support-check.json"
```

Run under an account that can access the systems checked and write to the configured report directory.

## Configure Health Monitoring delivery

Reports are always written locally. When `ServerStatusApi.Enabled` is `true`, the report checks are also posted to the Health Monitoring API. Normal runs do not send email. If the API post fails and `Email.Enabled` is `true` in the local configuration, the script sends a failure notification email containing the API endpoint, error message, check summary, and optionally the generated JSON and HTML reports.

```powershell
Copy-Item .\ScheduledTasks\DailySupportCheck\daily-support-check.local.example.json .\ScheduledTasks\DailySupportCheck\daily-support-check.local.json
```

Configure `ServerStatusApi.BaseUrl` and optionally `ServerStatusApi.ServerName`. If `ServerName` is empty, the machine's `COMPUTERNAME` is used; set a stable name explicitly if the machine name may change. The server name is URL-encoded and substituted into `{serverName}` in `SupportChecksPath`. The request body contains only `overallStatus` and the API-compatible `checks` array.

## Tests

The tests do not require external services:

```powershell
Import-Module Pester
$config = [PesterConfiguration]::Default
$config.TestRegistry.Enabled = $false
$config.TestDrive.Enabled = $false
$config.Run.Path = @('.\ScheduledTasks\DailySupportCheck\Tests\Invoke-DailySupportCheck.Tests.ps1')
Invoke-Pester -Configuration $config
```
