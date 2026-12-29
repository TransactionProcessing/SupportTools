using MerchantPos.EF.Persistence;
using SecurityService.Client;
using TransactionProcessing.Shared.Logger;
using TransactionProcessing.UnionResults;
using Results = TransactionProcessing.UnionResults.Results;
using MerchantPos.EF.Models;
using SecurityService.DataTransferObjects;
using TransactionProcessing.MerchantPos.Runtime;
using System.Security.Cryptography;
using System.Collections.Concurrent;

public class MerchantRuntime
{
    private readonly IApiClient ApiClient;
    private readonly ISecurityServiceClient SecurityServiceClient;
    private readonly IEfRepository Repository;
    private readonly MerchantMetrics Metrics;
    private const int DepositConfirmationAttempts = 3;
    private static readonly TimeSpan DepositRecoveryCooldown = TimeSpan.FromMinutes(5);
    private readonly ConcurrentDictionary<Guid, PendingDeposit> PendingDeposits = new();
    private readonly TimeProvider Clock;
    private sealed class PendingDeposit(string reference, DateTimeOffset submittedAt)
    {
        public string Reference { get; } = reference;
        public DateTimeOffset SubmittedAt { get; } = submittedAt;
        public int Checks { get; set; }
        public bool Recovering { get; set; }
    }
    public MerchantRuntime(IApiClient apiClient,
                           ISecurityServiceClient securityServiceClient,
                           IEfRepository repository,
                           MerchantMetrics metrics,
                           TimeProvider? clock = null)
    {
        ApiClient = apiClient;
        this.SecurityServiceClient = securityServiceClient;
        Repository = repository;
        this.Metrics = metrics;
        Clock = clock ?? TimeProvider.System;
    }

    private TokenResponse? CurrentServiceToken;
    private TokenResponse? CurrentUserToken;
    private (String clientId, String clientSecret) ServiceClientCredentials = default!;
    private (String clientId, String clientSecret) PosClientCredentials = default!;
    public async Task RunAsync((String clientId, String clientSecret) serviceClient, (String clientId, String clientSecret) posClient , MerchantConfig config, CancellationToken cancellationToken)
    {
        Logger.LogInformation($"MerchantRuntime started for {config.MerchantName}");
        this.ServiceClientCredentials = serviceClient;
        this.PosClientCredentials = posClient;
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await StartupSequence(config, cancellationToken);
                await RunMainLoop( config, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                Logger.LogError($"Runtime crashed for merchant {config.MerchantName}. Restarting in 5s...", ex);
                await Task.Delay(TimeSpan.FromSeconds(5), cancellationToken);
            }
        }
    }

    private async Task<Result> GetServiceToken(CancellationToken cancellationToken)
    {
        if (this.CurrentServiceToken == null)
        {
            Result<TokenResponse> tokenResult = await this.SecurityServiceClient.GetToken(this.ServiceClientCredentials.clientId, this.ServiceClientCredentials.clientSecret, cancellationToken);
            if (tokenResult.Value is not Success<TokenResponse> { Value: var token })
                return tokenResult.WithoutPayload();
            Logger.LogDebug($"Token is {token.AccessToken}");
            this.CurrentServiceToken = token;
            return Results.Ok();
        }

        if (this.CurrentServiceToken.Expires.UtcDateTime.Subtract(DateTime.UtcNow) < TimeSpan.FromMinutes(2))
        {
            Logger.LogDebug($"Token is about to expire at {this.CurrentServiceToken.Expires.DateTime:O}");
            Result<TokenResponse> tokenResult = await this.SecurityServiceClient.GetToken(this.ServiceClientCredentials.clientId, this.ServiceClientCredentials.clientSecret, cancellationToken);
            if (tokenResult.Value is not Success<TokenResponse> { Value: var token })
                return tokenResult.WithoutPayload();
            Logger.LogDebug($"Token is {token.AccessToken}");
            this.CurrentServiceToken = token;
            return Results.Ok();
        }
        
        return Results.Ok();
    }

    private async Task<Result> GetUserToken(MerchantConfig config,
                                        CancellationToken cancellationToken)
    {
        if (this.CurrentUserToken == null)
        {
            Result<TokenResponse> tokenResult = await this.SecurityServiceClient.GetToken(config.Username, config.Password, this.PosClientCredentials.clientId, this.PosClientCredentials.clientSecret, cancellationToken);
            if (tokenResult.Value is not Success<TokenResponse> { Value: var token })
                return tokenResult.WithoutPayload();
            Logger.LogDebug($"Token is {token.AccessToken}");
            this.CurrentUserToken = token;
            return Results.Ok();
        }

        if (this.CurrentUserToken.Expires.UtcDateTime.Subtract(DateTime.UtcNow) < TimeSpan.FromMinutes(2))
        {
            Logger.LogDebug($"Token is about to expire at {this.CurrentUserToken.Expires.DateTime:O}");
            Result<TokenResponse> tokenResult = await this.SecurityServiceClient.GetToken(config.Username, config.Password, this.PosClientCredentials.clientId, this.PosClientCredentials.clientSecret, cancellationToken);
            if (tokenResult.Value is not Success<TokenResponse> { Value: var token })
                return tokenResult.WithoutPayload();
            Logger.LogDebug($"Token is {token.AccessToken}");
            this.CurrentUserToken = token;
            return Results.Ok();
        }

        return Results.Ok();
    }

    private async Task StartupSequence(MerchantConfig cfg,
                                       CancellationToken cancellationToken) {
        // 1. Token
        Result tokenResult = await this.GetServiceToken(cancellationToken);
        if (!tokenResult.IsSuccess())
        {
            Logger.LogWarning($"Failed to get service token during startup sequence.");
            return;
        }

        tokenResult = await this.GetUserToken(cfg, cancellationToken);

        if (!tokenResult.IsSuccess()) {
            Logger.LogWarning($"Failed to get token for merchant {cfg.MerchantName} during startup sequence.");
            return;
        }

        TokenResponse userToken = this.CurrentUserToken
            ?? throw new InvalidOperationException($"User token was not initialized for merchant {cfg.MerchantName}.");
        TokenResponse serviceToken = this.CurrentServiceToken
            ?? throw new InvalidOperationException($"Service token was not initialized for merchant {cfg.MerchantName}.");

        // 2. Load products
        Result<List<Product>> productsResult = await ApiClient.GetProductList(cfg, userToken, cancellationToken);
        if (productsResult.Value is not Success<List<Product>> { Value: var products }) {
            Logger.LogWarning($"Failed to get product list for merchant {cfg.MerchantName} during startup sequence.");
            return;
        }
        cfg.Products = products;
        
        // 3. Balance
        Result<decimal> balanceResult = await ApiClient.GetBalance(cfg, serviceToken, cancellationToken);
        if (balanceResult.Value is not Success<decimal> { Value: var balance }) {
            Logger.LogWarning($"Failed to get balance for merchant {cfg.MerchantName} during startup sequence.");
            return;
        }
        await Repository.UpdateBalance(cfg.MerchantId,cfg.MerchantName, balance);
        Metrics.SetBalance(cfg.MerchantId, balance);
        // 4. get the merchant record
        var merchant = await ApiClient.GetMerchant(cfg, userToken, cancellationToken);
        if (merchant.Value is not Success<MerchantResponse> { Value: { } merchantDetails })
        {
            throw new InvalidOperationException(merchant.GetErrorMessage() ?? $"Merchant details were not loaded for {cfg.MerchantName}.");
        }

        cfg.Merchant = merchantDetails;
    }

    private async Task RunMainLoop(MerchantConfig cfg,
                                   CancellationToken token) {
        TimeSpan saleInterval = TimeSpan.FromSeconds(cfg.SaleIntervalSeconds);

        while (!token.IsCancellationRequested) {
            Merchant merchant = await this.Repository.GetMerchant(cfg.MerchantId)
                ?? throw new InvalidOperationException($"Merchant {cfg.MerchantId} was not found.");
            DateTime currentTime = DateTime.UtcNow;
            MerchantResponse merchantConfig = cfg.Merchant
                ?? throw new InvalidOperationException($"Merchant details were not loaded for {cfg.MerchantName}.");
            (TimeSpan openingTime, TimeSpan closingTime) = GetTradingHours(cfg, merchantConfig, currentTime);
            if (currentTime.TimeOfDay < openingTime) {
                await SleepUntilOpeningAsync(cfg, currentTime, openingTime, token);
            }

            if (currentTime.TimeOfDay > closingTime) {
                await HandleAfterClosingAsync(cfg, merchant, currentTime, openingTime, token);
            }


            if (!cfg.Enabled) {
                Logger.LogInformation($"Merchant {cfg.MerchantName} is disabled. Sleeping.");
                await Task.Delay(TimeSpan.FromSeconds(30), token);
                continue;
            }
            
            DateTime now = DateTime.UtcNow;
            if (merchant.LastLogonDateTime.Date != now.Date)
            {
                Result tokenResult = await this.GetUserToken(cfg, token);
                if (!tokenResult.IsSuccess())
                {
                    Logger.LogWarning($"Failed to obtain token for daily logon for merchant {cfg.MerchantName}");
                }
                else
                {
                    TokenResponse userToken = this.CurrentUserToken
                        ?? throw new InvalidOperationException($"User token was not initialized for merchant {cfg.MerchantName}.");
                    await ApiClient.SendLogon(cfg, userToken, merchant.TransactionNumber, token);
                    await this.Repository.UpdateLastLogon(cfg.MerchantId, cfg.MerchantName, now);
                    Logger.LogInformation($"Performed daily logon for merchant {cfg.MerchantName} on {now:yyyy-MM-dd}");
                }
            }
            else {
                await DoSaleCycle(cfg, merchant.TransactionNumber, token);
            }

            await this.Repository.IncrementTransactionNumber(cfg.MerchantId, cfg.MerchantName);
            await Task.Delay(saleInterval, token);
        }
    }

    private static (TimeSpan openingTime, TimeSpan closingTime) GetTradingHours(
        MerchantConfig cfg,
        MerchantResponse merchantConfig,
        DateTime currentTime)
    {
        Boolean found = merchantConfig.OpeningHours.TryGetValue(currentTime.DayOfWeek, out var openingHours);
        if (found == false) {
            return (cfg.OpeningTime.ToTimeSpan(), cfg.ClosingTime.ToTimeSpan());
        }

        if (openingHours is null)
        {
            throw new InvalidOperationException($"Opening hours were not configured for {cfg.MerchantName} on {currentTime.DayOfWeek}.");
        }

        TimeSpan openingTime = TimeSpan.ParseExact(openingHours.Opening, "hhmm", null);
        TimeSpan closingTime = TimeSpan.ParseExact(openingHours.Closing, "hhmm", null);
        return (openingTime, closingTime);
    }

    private async Task SleepUntilOpeningAsync(MerchantConfig cfg, DateTime currentTime, TimeSpan openingTime, CancellationToken token)
    {
        TimeSpan delay = openingTime - currentTime.TimeOfDay;
        Logger.LogInformation($"Merchant {cfg.MerchantName} sleeping until opening time {cfg.OpeningTime}");
        await Task.Delay(delay, token);
    }

    private async Task HandleAfterClosingAsync(MerchantConfig cfg, Merchant merchant, DateTime currentTime, TimeSpan openingTime, CancellationToken token)
    {
        if (currentTime.Date > merchant.LastEndOfDayDateTime.Date) {
            await DoReconciliation(cfg, token);
        }

        TimeSpan delay = openingTime - currentTime.TimeOfDay;
        if (delay < TimeSpan.Zero) {
            delay += TimeSpan.FromDays(1);
        }

        Logger.LogInformation($"Merchant {cfg.MerchantName} sleeping until opening time {cfg.OpeningTime}");
        await Task.Delay(delay, token);
    }

    private async Task DoSaleCycle(MerchantConfig cfg,Int32 transactionNumber, CancellationToken cancellationToken)
    {
        Result tokenResult = await this.GetServiceToken(cancellationToken);
        if (!tokenResult.IsSuccess())
            return;
        TokenResponse serviceToken = this.CurrentServiceToken
            ?? throw new InvalidOperationException($"Service token was not initialized for merchant {cfg.MerchantName}.");
        tokenResult = await this.GetUserToken(cfg, cancellationToken);
        if (!tokenResult.IsSuccess())
            return;
        TokenResponse userToken = this.CurrentUserToken
            ?? throw new InvalidOperationException($"User token was not initialized for merchant {cfg.MerchantName}.");

        // The local database is only a cache. Other services and operators can
        // change the host balance while this worker is running, so never use
        // the cached value to decide whether a sale can proceed or a deposit is due.
        Result<decimal> balanceResult = await ApiClient.GetBalance(cfg, serviceToken, cancellationToken);
        if (balanceResult.Value is not Success<decimal> { Value: var balance })
        {
            Logger.LogWarning($"Could not refresh host balance for merchant {cfg.MerchantName}; skipping sale cycle.");
            return;
        }

        await Repository.UpdateBalance(cfg.MerchantId, cfg.MerchantName, balance);
        Metrics.SetBalance(cfg.MerchantId, balance);

        // A balance can change independently of a deposit. Confirm its reference
        // in host history, then use the current balance for sale decisions.
        if (PendingDeposits.TryGetValue(cfg.MerchantId, out var pending))
        {
            Result<bool>? confirmation = null;
            try
            {
                confirmation = await ApiClient.IsDepositConfirmed(
                    cfg, serviceToken, pending.Reference, pending.SubmittedAt, cancellationToken);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                Logger.LogError($"Could not check deposit {pending.Reference} for merchant {cfg.MerchantName}.", ex);
            }
            if (confirmation?.Value is Success<bool> { Value: true })
            {
                PendingDeposits.TryRemove(cfg.MerchantId, out _);
                Logger.LogInformation($"Confirmed deposit {pending.Reference} for merchant {cfg.MerchantName}.");

                // The deposit may have landed after the balance read above.
                // Refresh before making another funding or sale decision.
                Result<decimal> refreshed = await ApiClient.GetBalance(cfg, serviceToken, cancellationToken);
                if (refreshed.Value is not Success<decimal> { Value: var confirmedBalance })
                {
                    Logger.LogWarning($"Could not refresh balance after confirming deposit {pending.Reference} for merchant {cfg.MerchantName}; skipping sale cycle.");
                    return;
                }

                balance = confirmedBalance;
                await Repository.UpdateBalance(cfg.MerchantId, cfg.MerchantName, balance);
                Metrics.SetBalance(cfg.MerchantId, balance);
            }
            else
            {
                pending.Checks++;
                if (!pending.Recovering && pending.Checks >= DepositConfirmationAttempts)
                {
                    pending.Recovering = true;
                    Metrics.IncrementDepositRecoveries(cfg.MerchantId);
                    Logger.LogWarning($"Deposit {pending.Reference} for merchant {cfg.MerchantName} remains unconfirmed after {pending.Checks} checks. Resuming sales with the observed balance; holding further deposits during cooldown.");
                }

                if (!pending.Recovering)
                    return;

                if (Clock.GetUtcNow() - pending.SubmittedAt >= DepositRecoveryCooldown)
                {
                    PendingDeposits.TryRemove(cfg.MerchantId, out _);
                    Logger.LogWarning($"Deposit {pending.Reference} for merchant {cfg.MerchantName} remains unconfirmed after cooldown. Re-evaluating funding from the current host balance.");
                }
            }
        }

        // Restore the configured minimum before attempting another sale.
        if (balance < cfg.DepositThreshold && !PendingDeposits.ContainsKey(cfg.MerchantId))
        {
            await SendAutomaticDeposit(cfg, serviceToken, cancellationToken);
            return;
        }

        if (balance <= 0)
        {
            Logger.LogWarning($"Merchant {cfg.MerchantName} has no available balance while a deposit is pending.");
            return;
        }

        // Random product
        Product product = cfg.Products[RandomNumberGenerator.GetInt32(cfg.Products.Count)];

        Decimal value = product.Value switch
        {
            0 => RandomNumberGenerator.GetInt32(9, 250),
            _ => product.Value
        };

        // Possible intentional fail
        bool induceFail = NextDouble() < cfg.FailureInjectionProbability;
        decimal saleValue = induceFail ? balance + 10 : value;
        
        Result<SaleResponse> result = await ApiClient.SendSale(cfg, userToken, product, saleValue, transactionNumber, cancellationToken);

        if (result.Value is not Success<SaleResponse> { Value: var sale })
        {
            Logger.LogWarning($"Sale failed for merchant {cfg.MerchantName} with error: {result.GetErrorMessage()}");
            Metrics.IncrementFailedSales(cfg.MerchantId);
            return;
        }

        if (sale.Authorised)
        {
            Metrics.IncrementSales(cfg.MerchantId);
            await Repository.UpdateTotals(cfg.MerchantId, product.OperatorId, product.ContractId, saleValue);
        }
        else {
            Metrics.IncrementFailedSales(cfg.MerchantId);
        }

        // Refresh after the transaction as host-side fees or other balance
        // adjustments may make the locally predicted amount inaccurate.
        Result<decimal> refreshedBalance = await ApiClient.GetBalance(cfg, serviceToken, cancellationToken);
        if (refreshedBalance.Value is not Success<decimal> { Value: var newBalance })
        {
            Logger.LogWarning($"Could not refresh host balance after sale for merchant {cfg.MerchantName}; next sale will be skipped if the host balance remains unavailable.");
            return;
        }

        await Repository.UpdateBalance(cfg.MerchantId, cfg.MerchantName, newBalance);
        Metrics.SetBalance(cfg.MerchantId, newBalance);

        if (sale.Authorised && newBalance < cfg.DepositThreshold && !PendingDeposits.ContainsKey(cfg.MerchantId))
        {
            await SendAutomaticDeposit(cfg, serviceToken, cancellationToken);
        }
    }

    private async Task SendAutomaticDeposit(MerchantConfig cfg, TokenResponse token, CancellationToken cancellationToken)
    {
        string reference = $"AutoDeposit-{Guid.NewGuid():N}";
        DateTimeOffset submittedAt = Clock.GetUtcNow();
        // A failed response can be ambiguous if the host accepted the request
        // before the connection failed. Keep the reference for reconciliation.
        PendingDeposits[cfg.MerchantId] = new PendingDeposit(reference, submittedAt);
        Result result = await ApiClient.SendDeposit(cfg, token, cfg.DepositAmount, reference, cancellationToken);
        if (!result.IsSuccess())
        {
            Logger.LogWarning($"Automatic deposit {reference} returned a failure for merchant {cfg.MerchantName}; checking host history before further deposits.");
            return;
        }

        Logger.LogInformation($"Automatic deposit {reference} accepted for merchant {cfg.MerchantName}.");
    }

    private static double NextDouble()
    {
        var sample = RandomNumberGenerator.GetInt32(int.MaxValue);
        return sample / (double)int.MaxValue;
    }

    private async Task DoReconciliation(MerchantConfig cfg, CancellationToken cancellationToken)
    {
        Result tokenResult = await this.GetUserToken(cfg, cancellationToken);
        if (!tokenResult.IsSuccess())
            return;
        TokenResponse userToken = this.CurrentUserToken
            ?? throw new InvalidOperationException($"User token was not initialized for merchant {cfg.MerchantName}.");

        List<OperatorTotal> totals = await Repository.GetTotals(cfg.MerchantId);
        Result reconciliation = await ApiClient.SendReconciliation(cfg, userToken, totals, cancellationToken);
        if (!reconciliation.IsSuccess())
        {
            Logger.LogWarning($"Could not complete reconciliation for merchant {cfg.MerchantId}. {reconciliation.GetErrorMessage()}");
            return;
        }

        // Clear totals
        await this.Repository.UpdateLastEndOfDay(cfg.MerchantId, cfg.MerchantName, DateTime.UtcNow);
        await Repository.ClearTotals(cfg.MerchantId);

        this.Metrics.SetLastEndOfDay(cfg.MerchantId);
    }
}
