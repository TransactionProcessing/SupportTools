using System.Net;
using System.Security.Claims;
using System.Text;
using HealthMonitoring.LogSearch;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Configuration;

namespace HealthMonitoring.Tests.LogSearch;

public sealed class LogSearchTests
{
    [Theory]
    [InlineData("INFO", "Information")]
    [InlineData("Information", "Information")]
    [InlineData("WARN", "Warning")]
    [InlineData("warning", "Warning")]
    [InlineData("ERROR", "Error")]
    public void Severity_summary_accepts_nlog_and_standard_names(String value, String expected)
    {
        Assert.Equal(7L, LogSeverity.Count([new(value, 7), new("Debug", 3)], expected));
    }

    [Fact]
    public void Severity_summary_combines_aliases()
    {
        Assert.Equal(9L, LogSeverity.Count([new("INFO", 4), new("Information", 5)], "Information"));
        Assert.Equal(6L, LogSeverity.Count([new("WARN", 2), new("Warning", 4)], "Warning"));
    }

    [Fact]
    public void Access_requires_authenticated_user_and_configured_role()
    {
        ClaimsPrincipal user = new(new ClaimsIdentity([new Claim(ClaimTypes.Role, "LogReaders")], "test"));
        Assert.True(LogSearchAccess.HasRole(user, "LogReaders"));
        Assert.False(LogSearchAccess.HasRole(user, "Other"));
        Assert.False(LogSearchAccess.HasRole(user, null));
        Assert.False(LogSearchAccess.HasRole(new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Role, "LogReaders")])), "LogReaders"));
    }

    [Fact]
    public void Validation_rejects_invalid_ranges_and_typed_filters()
    {
        DateTimeOffset end = DateTimeOffset.Parse("2026-12-17T12:00:00Z");
        LogQuery query = new(end.AddHours(-24), end, null, null, null, []);
        Assert.Null(LogQueryValidation.Validate(query));
        Assert.NotNull(LogQueryValidation.Validate(query with { FromUtc = end }));
        Assert.NotNull(LogQueryValidation.Validate(query with { FromUtc = end.AddDays(-32) }));
        Assert.NotNull(LogQueryValidation.Validate(query with { Filters = [new("duration", "number", "NaN")] }));
        Assert.NotNull(LogQueryValidation.Validate(query with { Filters = [new("retry", "boolean", "yes")] }));
        Assert.Null(LogQueryValidation.Validate(query with { Filters = [new("duration", "number", "12.5"), new("retry", "boolean", "false")] }));
    }

    [Fact]
    public async Task Search_sends_cursor_and_exact_filters_with_key_only_in_header()
    {
        using CaptureHandler handler = new();
        CentralLogSearchClient client = new(new ClientFactory(handler), Configuration("https://logs.example"));
        DateTimeOffset end = DateTimeOffset.Parse("2026-12-17T12:00:00Z");
        LogQuery query = new(end.AddHours(-24), end, "Service A", null, null,
            [new("operation", "string", "A&B"), new("retry", "boolean", "false")]);
        LogPage page = await client.SearchAsync(query, 20, "opaque+/=", CancellationToken.None);
        Assert.Empty(page.Items);
        Assert.NotNull(handler.Uri);
        var parameters = QueryHelpers.ParseQuery(handler.Uri!.Query);
        Assert.Equal("Service A", parameters["serviceName"].ToString());
        Assert.Equal("opaque+/=", parameters["cursor"].ToString());
        Assert.Equal(2, parameters["filter"].Count);
        Assert.Equal("secret-key", handler.Key);
        Assert.DoesNotContain("secret-key", handler.Uri.ToString());
    }

    [Fact]
    public async Task Insecure_endpoint_is_rejected_before_sending()
    {
        using CaptureHandler handler = new();
        CentralLogSearchClient client = new(new ClientFactory(handler), Configuration("http://logs.example"));
        await Assert.ThrowsAsync<HttpRequestException>(() => client.GetServicesAsync(CancellationToken.None));
        Assert.Null(handler.Uri);
    }

    private static IConfiguration Configuration(String url) => new ConfigurationBuilder().AddInMemoryCollection(
        new Dictionary<String, String?> { ["CentralLogging:BaseUrl"] = url, ["CentralLogging:ApiKey"] = "secret-key" }).Build();

    private sealed class ClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(String name) => new(handler, disposeHandler: false);
    }

    private sealed class CaptureHandler : HttpMessageHandler
    {
        public Uri? Uri { get; private set; }
        public String? Key { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Uri = request.RequestUri;
            Key = request.Headers.GetValues("X-Log-Api-Key").Single();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"items\":[],\"nextCursor\":null}", Encoding.UTF8, "application/json")
            });
        }
    }
}
