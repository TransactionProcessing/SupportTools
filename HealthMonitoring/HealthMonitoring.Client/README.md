# HealthMonitoring.Client

Reusable .NET client for configuration-based service self-registration and dependency mapping.

For automatic registration at application startup, add this configuration:

```json
{
  "HealthMonitoring": {
    "MonitoringServerUrl": "https://localhost:9620/",
    "Service": {
      "ServiceId": "payments-api",
      "Name": "Payments API",
      "HealthUrl": "https://payments-api/health"
    },
    "Dependencies": [
      {
        "DependencyName": "Security Service",
        "TargetServiceId": "security-service"
      }
    ]
  }
}
```

Then add one line during service registration:

```csharp
services.AddHealthMonitoringRegistration(configuration);
```

The client registers the service and dependency mappings once during application startup. Registration is idempotent.
If the `HealthMonitoring` section is absent, no registration is attempted and the application starts normally.

Dependency mappings are resolved by `TargetServiceId` and are created or updated as needed.
