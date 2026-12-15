using System.Net;
using System.Text.Json;
using SecurityService.Client;
using TransactionProcessing.MerchantFileProcessor.Clients;
using TransactionProcessing.MerchantFileProcessor.Configuration;
using TransactionProcessing.UnionResults;
using Xunit;

namespace TransactionProcessing.MerchantFileProcessor.Tests;

public sealed class SecurityServiceTokenTests
{
    [Fact]
    public async Task Token_provider_uses_a_new_client_after_the_address_changes()
    {
        var address = "https://first.example";
        using var handler = new UnauthorizedHandler();
        using var http = new HttpClient(handler);
        var state = new MerchantProcessingConfigurationState();
        state.Set(new MerchantProcessingConfigurationSnapshot(new MerchantProcessingOptions
        {
            Authentication = new AuthenticationOptions { ClientId = "client", ClientSecret = "secret" },
            ServiceEndpoints = new ServiceEndpointOptions { SecurityService = address }
        }, string.Empty, DateTimeOffset.UtcNow));
        var provider = new SharedAccessTokenProvider(() => new SecurityServiceClient(_ => address, http,
            value => JsonSerializer.Serialize(value), (json, type) => JsonSerializer.Deserialize(json, type)!), state);
        await provider.GetAccessToken(CancellationToken.None);
        Assert.Equal("first.example", handler.RequestUri?.Host);
        address = "https://second.example";
        state.Current.ServiceEndpoints.SecurityService = address;
        await provider.GetAccessToken(CancellationToken.None);
        Assert.Equal("second.example", handler.RequestUri?.Host);
    }

    [Fact]
    public async Task GetAccessToken_exposes_a_real_security_client_unauthorized_response()
    {
        using var handler = new UnauthorizedHandler();
        using var http = new HttpClient(handler);
        var client = new SecurityServiceClient(key => key == "SecurityService" ? "https://security.example" : string.Empty,
            http, value => JsonSerializer.Serialize(value), (json, type) => JsonSerializer.Deserialize(json, type)!);
        var state = new MerchantProcessingConfigurationState();
        state.Set(new MerchantProcessingConfigurationSnapshot(new MerchantProcessingOptions
        {
            Authentication = new AuthenticationOptions { ClientId = "test-client", ClientSecret = "test-secret" }
        }, string.Empty, DateTimeOffset.UtcNow));
        var provider = new SharedAccessTokenProvider(() => client, state);

        var result = await provider.GetAccessToken(CancellationToken.None);

        Assert.Contains("invalid_client", result.GetErrorMessage());
        Assert.Equal("security.example", handler.RequestUri?.Host);
    }

    private sealed class UnauthorizedHandler : HttpMessageHandler
    {
        public Uri? RequestUri { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestUri = request.RequestUri;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized)
            {
                Content = new StringContent("invalid_client")
            });
        }
    }
}
