using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;

namespace HealthMonitoring.LogSearch;

public interface ICentralLogSearchClient
{
    Task<LogServices> GetServicesAsync(CancellationToken token);
    Task<LogFields> GetFieldsAsync(String service, CancellationToken token);
    Task<LogPage> SearchAsync(LogQuery query, Int32 take, String? cursor, CancellationToken token);
    Task<LogAggregates> AggregateAsync(LogQuery query, CancellationToken token);
    Task<LogExport> ExportAsync(LogQuery query, Int32 maxRows, CancellationToken token);
}

public sealed class CentralLogSearchClient(IHttpClientFactory clients, IConfiguration configuration) : ICentralLogSearchClient
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private const Int32 MaximumExportBytes = 16 * 1024 * 1024;

    public Task<LogServices> GetServicesAsync(CancellationToken token) =>
        GetAsync<LogServices>("services", [], token);

    public Task<LogFields> GetFieldsAsync(String service, CancellationToken token) =>
        GetAsync<LogFields>("fields", [new("serviceName", service)], token);

    public Task<LogPage> SearchAsync(LogQuery query, Int32 take, String? cursor, CancellationToken token)
    {
        if (take is < 1 or > 500) throw new ArgumentOutOfRangeException(nameof(take));
        List<KeyValuePair<String, String?>> parameters = QueryParameters(query);
        parameters.Add(new("take", take.ToString(CultureInfo.InvariantCulture)));
        if (cursor is not null) parameters.Add(new("cursor", cursor));
        return GetAsync<LogPage>("page", parameters, token);
    }

    public Task<LogAggregates> AggregateAsync(LogQuery query, CancellationToken token)
    {
        List<KeyValuePair<String, String?>> parameters = QueryParameters(query);
        parameters.Add(new("bucket", query.ToUtc - query.FromUtc <= TimeSpan.FromDays(2) ? "hour" : "day"));
        parameters.Add(new("groupTake", "500"));
        return GetAsync<LogAggregates>("aggregates", parameters, token);
    }

    public async Task<LogExport> ExportAsync(LogQuery query, Int32 maxRows, CancellationToken token)
    {
        if (maxRows is < 1 or > 1000) throw new ArgumentOutOfRangeException(nameof(maxRows));
        using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        token = timeout.Token;
        List<KeyValuePair<String, String?>> parameters = QueryParameters(query);
        parameters.Add(new("maxRows", maxRows.ToString(CultureInfo.InvariantCulture)));
        using HttpResponseMessage response = await SendAsync("export", parameters, token);
        Boolean truncated = response.Headers.TryGetValues("X-Log-Export-Truncated", out var values) &&
                            Boolean.TryParse(values.FirstOrDefault(), out Boolean flag) && flag;
        await using Stream stream = await response.Content.ReadAsStreamAsync(token);
        using MemoryStream output = new();
        Byte[] buffer = new Byte[81920];
        Int32 read;
        while ((read = await stream.ReadAsync(buffer, token)) > 0)
        {
            if (output.Length + read > MaximumExportBytes) throw new HttpRequestException("Export size limit exceeded.");
            await output.WriteAsync(buffer.AsMemory(0, read), token);
        }
        return new LogExport(output.ToArray(), truncated);
    }

    private async Task<T> GetAsync<T>(String route, List<KeyValuePair<String, String?>> parameters, CancellationToken token)
    {
        using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        token = timeout.Token;
        using HttpResponseMessage response = await SendAsync(route, parameters, token);
        return await response.Content.ReadFromJsonAsync<T>(JsonOptions, token)
               ?? throw new HttpRequestException("Empty log service response.");
    }

    private async Task<HttpResponseMessage> SendAsync(String route, List<KeyValuePair<String, String?>> parameters, CancellationToken token)
    {
        if (!Uri.TryCreate(configuration["CentralLogging:BaseUrl"], UriKind.Absolute, out Uri? address) ||
            address.Scheme != Uri.UriSchemeHttps || !String.IsNullOrEmpty(address.UserInfo) ||
            !String.IsNullOrEmpty(address.Query) || !String.IsNullOrEmpty(address.Fragment) ||
            String.IsNullOrWhiteSpace(configuration["CentralLogging:ApiKey"]))
            throw new HttpRequestException("Log service is not configured.");

        String url = QueryHelpers.AddQueryString(new Uri(address, "/api/logs/" + route).AbsoluteUri, parameters);
        using HttpRequestMessage request = new(HttpMethod.Get, url);
        request.Headers.Add("X-Log-Api-Key", configuration["CentralLogging:ApiKey"]);
        using HttpClient client = clients.CreateClient("CentralLogging");
        HttpResponseMessage response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        if (!response.IsSuccessStatusCode)
        {
            response.Dispose();
            throw new HttpRequestException("Log service request failed.");
        }
        return response;
    }

    private static List<KeyValuePair<String, String?>> QueryParameters(LogQuery query)
    {
        String? error = LogQueryValidation.Validate(query);
        if (error is not null) throw new ArgumentException(error, nameof(query));
        List<KeyValuePair<String, String?>> parameters =
        [
            new("fromUtc", query.FromUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture)),
            new("toUtc", query.ToUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture))
        ];
        if (!String.IsNullOrWhiteSpace(query.ServiceName)) parameters.Add(new("serviceName", query.ServiceName));
        if (query.TenantId.HasValue) parameters.Add(new("tenantId", query.TenantId.Value.ToString()));
        if (query.CorrelationId.HasValue) parameters.Add(new("correlationId", query.CorrelationId.Value.ToString()));
        foreach (LogFilter filter in query.Filters) parameters.Add(new("filter", JsonSerializer.Serialize(filter, JsonOptions)));
        return parameters;
    }
}
