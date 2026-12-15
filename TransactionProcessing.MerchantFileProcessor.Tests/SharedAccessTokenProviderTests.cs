using Moq;
using SecurityService.Client;
using TransactionProcessing.MerchantFileProcessor.Clients;
using TransactionProcessing.MerchantFileProcessor.Configuration;
using TransactionProcessing.UnionResults;
using Xunit;

namespace TransactionProcessing.MerchantFileProcessor.Tests;

public sealed class SharedAccessTokenProviderTests
{
    [Fact]
    public async Task GetAccessToken_preserves_security_client_failure_details()
    {
        var security = new Mock<ISecurityServiceClient>(MockBehavior.Strict);
        security.Setup(client => client.GetToken("client", "secret", CancellationToken.None))
            .ReturnsAsync(new Error(ErrorType.Failure, "invalid_client"));
        var provider = new SharedAccessTokenProvider(() => security.Object, CreateState("client", "secret"));

        var result = await provider.GetAccessToken(CancellationToken.None);

        Assert.Contains("invalid_client", result.GetErrorMessage());
    }

    [Fact]
    public async Task GetAccessToken_reports_missing_credentials_without_calling_security_service()
    {
        var security = new Mock<ISecurityServiceClient>(MockBehavior.Strict);
        var provider = new SharedAccessTokenProvider(() => security.Object, CreateState("client", ""));

        var result = await provider.GetAccessToken(CancellationToken.None);

        Assert.Contains("ClientId and ClientSecret", result.GetErrorMessage());
        security.VerifyNoOtherCalls();
    }

    private static MerchantProcessingConfigurationState CreateState(string clientId, string clientSecret)
    {
        var state = new MerchantProcessingConfigurationState();
        state.Set(new MerchantProcessingConfigurationSnapshot(new MerchantProcessingOptions
        {
            Authentication = new AuthenticationOptions { ClientId = clientId, ClientSecret = clientSecret }
        }, string.Empty, DateTimeOffset.UtcNow));
        return state;
    }
}
