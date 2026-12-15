using SecurityService.Client;
using SecurityService.DataTransferObjects;
using TransactionProcessing.Shared.Logger;
using TransactionProcessing.UnionResults;
using TransactionProcessing.MerchantFileProcessor.Configuration;
using Results = TransactionProcessing.UnionResults.Results;

namespace TransactionProcessing.MerchantFileProcessor.Clients;

public interface IAccessTokenProvider
{
    Task<Result<SharedAccessTokenProvider.CachedToken>> GetAccessToken(CancellationToken cancellationToken);
}

public sealed class SharedAccessTokenProvider(
    Func<ISecurityServiceClient> createSecurityServiceClient,
    IMerchantProcessingConfigurationState configurationState) : IAccessTokenProvider
{
    private readonly SemaphoreSlim refreshLock = new(1, 1);
    private TokenCache? currentToken;

    public async Task<Result<CachedToken>> GetAccessToken(CancellationToken cancellationToken)
    {
        var settings = configurationState.Current;
        var cached = this.currentToken;
        if (IsTokenValid(cached, settings))
        {
            return Results.Ok(cached!.Token);
        }

        await this.refreshLock.WaitAsync(cancellationToken);

        try
        {
            settings = configurationState.Current;
            cached = this.currentToken;
            if (IsTokenValid(cached, settings))
            {
                return Results.Ok(cached!.Token);
            }

            var tokenResult = await this.RequestToken(settings.Authentication, cancellationToken);

            if (tokenResult.Value is Success<CachedToken> { Value: var token })
            {
                this.currentToken = new TokenCache(token, settings.Authentication.ClientId,
                    settings.Authentication.ClientSecret, settings.ServiceEndpoints.SecurityService);
                Logger.LogInformation($"Retrieved shared access token that expires at {token.ExpiresUtc:O}");
            }

            return tokenResult;
        }
        finally
        {
            this.refreshLock.Release();
        }
    }

    private async Task<Result<CachedToken>> RequestToken(AuthenticationOptions authentication, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(authentication.ClientId) || string.IsNullOrWhiteSpace(authentication.ClientSecret))
        {
            return new Error(ErrorType.Failure, "MerchantProcessing authentication requires ClientId and ClientSecret.");
        }

        var tokenResult = await createSecurityServiceClient().GetToken(
            authentication.ClientId,
            authentication.ClientSecret,
            cancellationToken);

        if (tokenResult.Value is not Success<TokenResponse> { Value: { } token })
        {
            return tokenResult.Value switch
            {
                Error error => error,
                ErrorList errors => errors,
                _ => new Error(ErrorType.Failure, "Security service client returned an uninitialized token result.")
            };
        }

        if (string.IsNullOrWhiteSpace(token.AccessToken))
        {
            return new Error(ErrorType.Failure, "Security service client returned an empty access token.");
        }

        return Results.Ok(new CachedToken(token.AccessToken, DateTimeOffset.UtcNow.AddSeconds(Convert.ToInt32(token.ExpiresIn))));
    }

    private static bool IsTokenValid(TokenCache? cached, MerchantProcessingOptions settings) =>
        cached is not null && cached.Token.ExpiresUtc > DateTimeOffset.UtcNow.AddMinutes(2) &&
        cached.ClientId == settings.Authentication.ClientId && cached.ClientSecret == settings.Authentication.ClientSecret &&
        cached.SecurityService == settings.ServiceEndpoints.SecurityService;

    private sealed record TokenCache(CachedToken Token, string ClientId, string ClientSecret, string SecurityService);

    public sealed record CachedToken(string AccessToken, DateTimeOffset ExpiresUtc);
}
