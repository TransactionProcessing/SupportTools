using System.Text.Json;

namespace HealthMonitoring.LogSearch;

public sealed record LogEvent(Guid EventId, DateTimeOffset TimestampUtc, String Severity, String ServiceName,
    Guid? CorrelationId, Guid? TenantId, Guid? MerchantId, String? TraceId, String? SpanId, String? RequestId,
    String Message, String? MessageTemplate, String? Exception, String PropertiesJson);

public sealed record LogPage(IReadOnlyList<LogEvent> Items, String? NextCursor);
public sealed record LogServices(String[] Services);
public sealed record LogField(String Name, String[] Types, Int64 EventCount, DateTimeOffset FirstSeenUtc, DateTimeOffset LastSeenUtc);
public sealed record LogFields(String ServiceName, LogField[] Fields);
public sealed record LogCount(String Value, Int64 Count);
public sealed record LogBucket(DateTimeOffset BucketStartUtc, Int64 Count);
public sealed record LogAggregates(LogCount[] BySeverity, LogCount[] ByService, LogBucket[] ByTimeBucket, String TimeBucket);
public sealed record LogFilter(String Field, String Type, String Value);
public sealed record LogQuery(DateTimeOffset FromUtc, DateTimeOffset ToUtc, String? ServiceName,
    Guid? TenantId, Guid? CorrelationId, IReadOnlyList<LogFilter> Filters);
public sealed record LogExport(Byte[] Data, Boolean Truncated);

public static class LogSeverity
{
    public static String Normalize(String severity) => severity.Trim().ToUpperInvariant() switch
    {
        "INFO" or "INFORMATION" => "Information",
        "WARN" or "WARNING" => "Warning",
        "ERROR" => "Error",
        _ => severity.Trim()
    };

    public static Int64 Count(IEnumerable<LogCount> counts, String severity) =>
        counts.Where(item => String.Equals(Normalize(item.Value), Normalize(severity), StringComparison.OrdinalIgnoreCase))
              .Sum(item => item.Count);
}

public static class LogSearchAccess
{
    public static String Policy => nameof(LogSearchAccess);

    public static Boolean HasRole(System.Security.Claims.ClaimsPrincipal user, String? role) =>
        user.Identity?.IsAuthenticated == true && !String.IsNullOrWhiteSpace(role) && user.IsInRole(role);
}

public static class LogQueryValidation
{
    public static String? Validate(LogQuery query)
    {
        if (query.FromUtc >= query.ToUtc) return "From must be earlier than To.";
        if (query.ToUtc - query.FromUtc > TimeSpan.FromDays(31)) return "Select a range of 31 days or less.";
        if (query.Filters.Count > 10) return "Use at most 10 structured filters.";
        foreach (LogFilter filter in query.Filters)
        {
            String? error = ValidateFilter(filter);
            if (error is not null) return error;
        }
        return null;
    }

    private static String? ValidateFilter(LogFilter filter)
    {
        if (String.IsNullOrWhiteSpace(filter.Field) || filter.Field.Length > 200 ||
            filter.Type is not ("string" or "number" or "boolean") || String.IsNullOrWhiteSpace(filter.Value))
            return "Choose a field, type and value for each filter.";
        if (filter.Type == "boolean" && filter.Value is not ("true" or "false"))
            return "Boolean values must be true or false.";
        return filter.Type == "number" && !IsJsonNumber(filter.Value) ? "Enter a valid JSON number." : null;
    }

    private static Boolean IsJsonNumber(String value)
    {
        try
        {
            using JsonDocument number = JsonDocument.Parse(value);
            return number.RootElement.ValueKind == JsonValueKind.Number;
        }
        catch (JsonException) { return false; }
    }
}
