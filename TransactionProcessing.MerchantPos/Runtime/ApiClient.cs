using MerchantPos.EF.Models;
using SecurityService.Client;
using TransactionProcessing.Shared.Logger;
using TransactionProcessing.UnionResults;
using System.Diagnostics.CodeAnalysis;
using System.Text;
using Newtonsoft.Json;
using SecurityService.DataTransferObjects;
using TransactionProcessing.Shared.Serialisation;
using System.Security.Cryptography;
using TransactionProcessor.Client;
using TransactionProcessor.DataTransferObjects;
using TransactionProcessor.DataTransferObjects.Requests.Merchant;
using TransactionProcessorACL.DataTransferObjects;
using TransactionProcessorACL.DataTransferObjects.Responses;
using OperatorTotalRequest = TransactionProcessorACL.DataTransferObjects.OperatorTotalRequest;
using TransactionProcessing.MerchantPos.Persistence;
using TransactionProcessor.DataTransferObjects.Responses.Merchant;
using Results = TransactionProcessing.UnionResults.Results;

namespace TransactionProcessing.MerchantPos.Runtime;

public interface IApiClient
{
    Task<Result<TokenResponse>> GetToken(String clientId, String clientSecret, MerchantConfig cfg, CancellationToken cancellationToken);

    Task<Result<MerchantResponse>> GetMerchant(MerchantConfig cfg, TokenResponse token, CancellationToken cancellationToken);

    Task<Result> SendLogon(MerchantConfig cfg, TokenResponse token, 
                           Int32 transactionNumber, CancellationToken cancellationToken);
    Task<Result<List<Product>>> GetProductList(MerchantConfig cfg, TokenResponse token, CancellationToken cancellationToken);
    Task<Result<Decimal>> GetBalance(MerchantConfig cfg, TokenResponse token, CancellationToken cancellationToken);
    Task<Result<SaleResponse>> SendSale(MerchantConfig cfg, TokenResponse token, Product product, Decimal value,
                                        Int32 transactionNumber, CancellationToken cancellationToken);
    Task<Result> SendDeposit(MerchantConfig cfg, TokenResponse token, decimal amount, string reference, CancellationToken cancellationToken);
    Task<Result<bool>> IsDepositConfirmed(MerchantConfig cfg, TokenResponse token, string reference, DateTimeOffset submittedAt, CancellationToken cancellationToken);
    Task<Result> SendReconciliation(MerchantConfig cfg, TokenResponse token, List<OperatorTotal> totals, CancellationToken cancellationToken);
}

public class ApiClient : TransactionProcessing.ClientProxyBase.ClientProxyBase, IApiClient {
    private const string AmountKey = "Amount";
    private const string DefaultCustomerAccountNumber = "07777777705";
    private readonly ISecurityServiceClient SecurityClient;
    private readonly ITransactionProcessorClient TransactionProcessorClient;
    private readonly MerchantPosSettingsStore SettingsStore;
    
    public ApiClient(ISecurityServiceClient securityClient,
                     ITransactionProcessorClient transactionProcessorClient,
                     HttpClient httpClient,
                     MerchantPosSettingsStore settingsStore,
                     Func<object, String> serialise,
                     Func<String, Type, Object> deserialise) : base(httpClient, serialise, deserialise) {
        this.SecurityClient = securityClient;
        this.TransactionProcessorClient = transactionProcessorClient;
        this.SettingsStore = settingsStore;
    }

    public async Task<Result<TokenResponse>> GetToken(String clientId,
                                                      String clientSecret,
                                                      MerchantConfig cfg,
                                                      CancellationToken cancellationToken) {
        return await this.SecurityClient.GetToken(cfg.Username, cfg.Password, clientId, clientSecret, cancellationToken);
    }

    public async Task<Result<MerchantResponse>> GetMerchant(MerchantConfig cfg,
                                                            TokenResponse token,
                                                            CancellationToken cancellationToken) {

        Guid estateId = cfg.EstateId;
        Guid merchantId = cfg.MerchantId;

        String requestUri = this.BuildRequestUrl($"api/merchants?applicationVersion={cfg.ApplicationVersion}");

        Logger.LogInformation("About to request merchant details");
        Logger.LogDebug($"Merchant Request details:  Estate Id {estateId} Merchant Id {merchantId} Access Token {token.AccessToken}");
        
        // Process the response
        Result<MerchantResponse> result = await this.Get<MerchantResponse>(requestUri, token.AccessToken, cancellationToken);
        
        if (!result.IsSuccess()) {
            Logger.LogInformation($"GetMerchant failed {result.GetErrorMessage()}");
        }

        return result;
    }

    public async Task<Result> SendLogon(MerchantConfig cfg,
                                        TokenResponse token,
                                        Int32 transactionNumber,
                                        CancellationToken cancellationToken) {

        LogonTransactionRequestMessage logonTransactionRequest = new() { ApplicationVersion = cfg.ApplicationVersion, DeviceIdentifier = cfg.DeviceIdentifier, TransactionDateTime = DateTime.UtcNow, TransactionNumber = transactionNumber.ToString("D4") };

        Result<LogonTransactionResponseMessage> result = await this.SendTransactionRequest<LogonTransactionRequestMessage, LogonTransactionResponseMessage>(logonTransactionRequest, "api/logontransactions", token, cancellationToken);

        if (!result.IsSuccess()) {
            Logger.LogWarning($"Logon failed for Merchant {cfg.MerchantName}");
        }

        return result.WithoutPayload();
    }

    public async Task<Result<List<Product>>> GetProductList(MerchantConfig cfg,
                                                            TokenResponse token,
                                                            CancellationToken cancellationToken) {
        List<Product> products = new();

        Guid estateId = cfg.EstateId;
        Guid merchantId = cfg.MerchantId;

        String requestUri = this.BuildRequestUrl($"api/merchants/contracts?applicationVersion={cfg.ApplicationVersion}");

        Logger.LogInformation("About to request merchant contracts");
        Logger.LogDebug($"Merchant Contract Request details:  Estate Id {estateId} Merchant Id {merchantId} Access Token {token.AccessToken}");

        Result<List<ContractResponseX>?> result = await this.Get<List<ContractResponseX>?>(requestUri, token.AccessToken, cancellationToken);

        // Process the response
        if (result.Value is not Success<List<ContractResponseX>?> success) {
            Logger.LogInformation($"GetMerchantContracts failed {result.GetErrorMessage()}");
            return ResultExtensions.AsFailure<List<Product>>(result.Value);
        }
        
        List<ContractResponseX> contracts = success.Value ?? [];
        Logger.LogInformation($"{contracts.Count} for merchant requested successfully");

        foreach (ContractResponseX contractResponse in contracts) {
            foreach (ContractProductX contractResponseProduct in contractResponse.Products) {
                products.Add(new Product {
                    ContractId = contractResponse.ContractId,
                    OperatorId = contractResponse.OperatorId,
                    ProductId = contractResponseProduct.ProductId,
                    ProductType = GetProductType(contractResponse.OperatorName),
                    Value = contractResponseProduct.Value ?? 0,
                    Name = contractResponseProduct.Name,
                    ProductSubType = GetProductSubType(contractResponse.OperatorName),
                });
            }
        }

        return Results.Ok(products);
    }

    public static ProductType GetProductType(String operatorName)
    {
        return operatorName switch
        {
            "Safaricom" => ProductType.MobileTopup,
            "Voucher" => ProductType.Voucher,
            "PataPawa PostPay" => ProductType.BillPayment,
            "PataPawa PrePay" => ProductType.BillPayment,
            _ => ProductType.NotSet,
        };
    }

    public static ProductSubType GetProductSubType(String operatorName)
    {
        return operatorName switch
        {
            "Safaricom" => ProductSubType.MobileTopup,
            "Voucher" => ProductSubType.Voucher,
            "PataPawa PostPay" => ProductSubType.BillPaymentPostPay,
            "PataPawa PrePay" => ProductSubType.BillPaymentPrePay,
            _ => ProductSubType.NotSet,
        };
    }

    public async Task<Result<Decimal>> GetBalance(MerchantConfig cfg,
                                          TokenResponse token,
                                          CancellationToken cancellationToken) {
        Result<MerchantBalanceResponse> result = await this.TransactionProcessorClient.GetMerchantBalance(token.AccessToken, cfg.EstateId, cfg.MerchantId, cancellationToken, liveBalance: true);
        
        if (result.Value is not Success<MerchantBalanceResponse> { Value: var balance }) {
            Logger.LogWarning($"Error retrieving merchant balance for merchant {cfg.MerchantName}");
            return ResultExtensions.AsFailure<Decimal>(result.Value);
        }
        
        return Results.Ok(balance.Balance);
    }

    public async Task<Result<SaleResponse>> SendSale(MerchantConfig cfg,
                                             TokenResponse token,
                                             Product product,
                                             Decimal value,
                                             Int32 transactionNumber,
                                             CancellationToken cancellationToken) {


        Result<List<SaleTransactionRequestMessage>> requests = product.ProductType switch {
            ProductType.MobileTopup => BuildMobileSaleTransactionRequestMessage(cfg, product, value, transactionNumber),
            ProductType.Voucher => BuildVoucherTransactionRequestMessage(cfg, product, value, transactionNumber),
            ProductType.BillPayment => await BuildBillPaymentTransactionRequestMessages(cfg, product, value, transactionNumber),
            _ => throw new NotImplementedException($"Product Type {product.ProductType} not implemented")
        };

        if (requests.Value is not Success<List<SaleTransactionRequestMessage>> { Value: var messages }) {
            Logger.LogWarning($"Error building transaction request for merchant {cfg.MerchantName} product {product.Name}");
            return ResultExtensions.AsFailure<SaleResponse>(requests.Value);
        }

        Boolean approved = false;
        foreach (SaleTransactionRequestMessage saleTransactionRequestMessage in messages) {
            Result<SaleTransactionResponseMessage> response = await this.SendTransactionRequest<SaleTransactionRequestMessage, SaleTransactionResponseMessage>(saleTransactionRequestMessage, "api/saletransactions", token, cancellationToken);
            if (response.Value is not Success<SaleTransactionResponseMessage> { Value: var sale }) {
                // Exit the loop on failure
                approved = false;
                break;
            }
            approved = sale.ResponseCode == "0000";
        }

        return Results.Ok(new SaleResponse(approved));
    }

    public async Task<Result> SendDeposit(MerchantConfig cfg,
                                  TokenResponse token,
                                  Decimal amount,
                                  string reference,
                                  CancellationToken cancellationToken) {
        var result = await this.TransactionProcessorClient.MakeMerchantDeposit(token.AccessToken, cfg.EstateId, cfg.MerchantId, new MakeMerchantDepositRequest {
            Amount = amount,
            DepositDateTime = DateTime.UtcNow,
            Reference = reference
        }, cancellationToken);

        if (!result.IsSuccess()) {
            Logger.LogWarning($"Error performing deposit for merchant {cfg.MerchantName}");
        }
        return result;

    }

    public async Task<Result<bool>> IsDepositConfirmed(MerchantConfig cfg, TokenResponse token,
        string reference, DateTimeOffset submittedAt, CancellationToken cancellationToken)
    {
        var result = await TransactionProcessorClient.GetMerchantBalanceHistory(
            token.AccessToken, cfg.EstateId, cfg.MerchantId,
            submittedAt.AddMinutes(-1), DateTimeOffset.UtcNow.AddMinutes(1), cancellationToken);
        if (result.Value is not Success<List<MerchantBalanceChangedEntryResponse>> { Value: var entries })
            return ResultExtensions.AsFailure<bool>(result.Value);

        return Results.Ok(entries.Any(entry => entry.Reference == reference));
    }

    public async Task<Result> SendReconciliation(MerchantConfig cfg,
                                                 TokenResponse token,
                                                 List<OperatorTotal> totals,
                                                 CancellationToken cancellationToken) {
        var invalidTotal = totals.FirstOrDefault(total => (total.TotalCount == 0) != (total.Total == 0m));
        if (invalidTotal is not null)
        {
            return Results.Fail(
                $"Operator {invalidTotal.OperatorId}, contract {invalidTotal.ContractId} has an inconsistent reconciliation total " +
                $"(count {invalidTotal.TotalCount}, value {invalidTotal.Total}). Count and value must both be zero or both be non-zero.");
        }

        var transactionCount = totals.Sum(total => total.TotalCount);
        var transactionValue = totals.Sum(total => total.Total);
        if ((transactionCount == 0 && transactionValue > 0m) || (transactionValue == 0m && transactionCount > 0))
        {
            return Results.Fail($"Inconsistent aggregate reconciliation totals (count {transactionCount}, value {transactionValue}).");
        }

        ReconciliationRequestMessage reconciliationRequest = new ReconciliationRequestMessage
        {
            ApplicationVersion = cfg.ApplicationVersion,
            TransactionDateTime = DateTime.UtcNow,
            DeviceIdentifier = cfg.DeviceIdentifier,
            TransactionCount = transactionCount,
            TransactionValue = transactionValue,
            OperatorTotals = new List<OperatorTotalRequest>()
        };
        foreach (var modelOperatorTotal in totals)
        {
            reconciliationRequest.OperatorTotals.Add(new OperatorTotalRequest
            {
                OperatorId = modelOperatorTotal.OperatorId,
                TransactionValue = modelOperatorTotal.Total,
                ContractId = modelOperatorTotal.ContractId,
                TransactionCount = modelOperatorTotal.TotalCount
            });
        }

        Result<ReconciliationResponseMessage> result = await this.SendTransactionRequest<ReconciliationRequestMessage, ReconciliationResponseMessage>(reconciliationRequest, "api/reconciliationtransactions", token, cancellationToken);

        if (!result.IsSuccess()) {
            Logger.LogWarning($"Error during reconciliation for merchant {cfg.MerchantName}");
        }
        return result.WithoutPayload();
    }

    private async Task<Result<List<SaleTransactionRequestMessage>>> BuildBillPaymentTransactionRequestMessages(MerchantConfig cfg,
                                                                                           Product product,
                                                                                           Decimal value,
                                                                                           Int32 transactionNumber) {
        // We need data setup at test host here for both post pay and pre pay bill payment products
        Result<(String accountNumber, String accountName, String mobileNumber)> extraDetails = product.ProductSubType switch {
            ProductSubType.BillPaymentPostPay => await this.CreateBillPaymentBill(value, CancellationToken.None),
            ProductSubType.BillPaymentPrePay => await this.CreateBillPaymentMeter(CancellationToken.None),
            _ => throw new InvalidOperationException($"Unsupported product subtype {product.ProductSubType}"),
        };

        if (extraDetails.Value is not Success<(String accountNumber, String accountName, String mobileNumber)> { Value: var account }) {
            return ResultExtensions.AsFailure<List<SaleTransactionRequestMessage>>(extraDetails.Value);
        }
        
        List<SaleTransactionRequestMessage> requestMessages = new();
        SaleTransactionRequestMessage getTransactionRequestMessage = new() {
            ProductId = product.ProductId,
            OperatorId = product.OperatorId,
            ApplicationVersion = cfg.ApplicationVersion,
            DeviceIdentifier = cfg.DeviceIdentifier,
            ContractId = product.ContractId,
            TransactionDateTime = DateTime.UtcNow,
            TransactionNumber = transactionNumber.ToString("D4")
        };

        if (product.ProductSubType == ProductSubType.BillPaymentPostPay) {
            getTransactionRequestMessage.AdditionalRequestMetadata = new Dictionary<String, String> { { "CustomerAccountNumber", account.accountNumber }, { "PataPawaPostPaidMessageType", "VerifyAccount" } };

        }
        else if (product.ProductSubType == ProductSubType.BillPaymentPrePay) {
            getTransactionRequestMessage.AdditionalRequestMetadata = new Dictionary<String, String> { { "MeterNumber", account.accountNumber }, { "PataPawaPrePayMessageType", "meter" } };
        }
        requestMessages.Add(getTransactionRequestMessage);

        // Now the actual payment request
        SaleTransactionRequestMessage paymentRequestMessage = new() {
            ProductId = product.ProductId,
            OperatorId = product.OperatorId,
            ApplicationVersion = cfg.ApplicationVersion,
            DeviceIdentifier = cfg.DeviceIdentifier,
            ContractId = product.ContractId,
            TransactionDateTime = DateTime.UtcNow,
            TransactionNumber = transactionNumber.ToString("D4")
        };

        if (product.ProductSubType == ProductSubType.BillPaymentPostPay) {
            // Add the additional request data
            paymentRequestMessage.AdditionalRequestMetadata = new Dictionary<String, String> {
                { "CustomerAccountNumber", account.accountNumber },
                { "CustomerName", account.accountName },
                { "MobileNumber", account.mobileNumber },
                { AmountKey, value.ToString() },
                { "PataPawaPostPaidMessageType", "ProcessBill" }
            };
        }
        else {
            paymentRequestMessage.AdditionalRequestMetadata = new Dictionary<String, String> {
                { "MeterNumber", account.accountNumber },
                { "CustomerName", account.accountName },
                { "PataPawaPrePayMessageType", "vend" }, 
                { AmountKey, value.ToString() },
            };
        }
        requestMessages.Add(paymentRequestMessage);
        
        return Results.Ok(requestMessages);
    }
    
    private Result<List<SaleTransactionRequestMessage>> BuildMobileSaleTransactionRequestMessage(MerchantConfig cfg,
                                                                                         Product product,
                                                                                         Decimal value, 
                                                                                         Int32 transactionNumber) {
        List<SaleTransactionRequestMessage> requestMessages = new();
        SaleTransactionRequestMessage saleTransactionRequest = new() {
            ProductId = product.ProductId,
            OperatorId = product.OperatorId,
            ApplicationVersion = cfg.ApplicationVersion,
            DeviceIdentifier = cfg.DeviceIdentifier,
            ContractId = product.ContractId,
            TransactionDateTime = DateTime.UtcNow,
            TransactionNumber = transactionNumber.ToString("D4")
        };
        
        saleTransactionRequest.AdditionalRequestMetadata = new Dictionary<String, String> { { AmountKey, value.ToString() }, { "CustomerAccountNumber", DefaultCustomerAccountNumber } };
        requestMessages.Add(saleTransactionRequest);
        return Results.Ok(requestMessages);
    }

    private Result<List<SaleTransactionRequestMessage>> BuildVoucherTransactionRequestMessage(MerchantConfig cfg,
                                                                                         Product product,
                                                                                         Decimal value,
                                                                                         Int32 transactionNumber)
    {
        List<SaleTransactionRequestMessage> requestMessages = new();
        SaleTransactionRequestMessage saleTransactionRequest = new()
        {
            ProductId = product.ProductId,
            OperatorId = product.OperatorId,
            ApplicationVersion = cfg.ApplicationVersion,
            DeviceIdentifier = cfg.DeviceIdentifier,
            ContractId = product.ContractId,
            TransactionDateTime = DateTime.UtcNow,
            TransactionNumber = transactionNumber.ToString("D4")
        };

        saleTransactionRequest.AdditionalRequestMetadata = new Dictionary<String, String> { 
            { AmountKey, value.ToString() }, 
            { "RecipientMobile", DefaultCustomerAccountNumber }
        };
        requestMessages.Add(saleTransactionRequest);
        return Results.Ok(requestMessages);
    }

    private async Task<Result<TResponse>> SendTransactionRequest<TRequest, TResponse>(TRequest request,
                                                                                      String route,
                                                                                      TokenResponse tokenResponse,
                                                                                      CancellationToken cancellationToken) {
        String requestUri = this.BuildRequestUrl(route);
        try {
            return await this.Post<TRequest, TResponse>(requestUri, request, tokenResponse.AccessToken, cancellationToken);
        }
        catch (Exception ex) {
            // An exception has occurred, add some additional information to the message

            var failure = ResultExtensions.FailureExtended("Error posting transaction", ex);
            return ResultExtensions.AsFailure<TResponse>(failure.Value);
        }
    }

    private String BuildRequestUrl(String route) {
        String baseAddress = this.SettingsStore.Current.ApiConfiguration.TransactionProcessorACL;

        String requestUri = $"{baseAddress}/{route}";

        return requestUri;
    }
    private async Task<Result<(String accountNumber, String accountName, String mobileNumber)>> CreateBillPaymentBill(Decimal billAmount, CancellationToken cancellationToken)
    {
        Int32 accountNumber = RandomNumberGenerator.GetInt32(1, 100000);
        String baseAddress = this.SettingsStore.Current.ApiConfiguration.TestHost;
        
        var body = new
        {
            due_date = DateTime.UtcNow.AddDays(1),
            amount = billAmount,
            account_number = accountNumber,
            account_name = $"Test Account {accountNumber}"
        };
        var content = new StringContent(StringSerialiser.Serialise(body), Encoding.UTF8, "application/json");

        var result = await this.Post($"{baseAddress}/api/developer/patapawapostpay/createbill", content, cancellationToken);

        if (!result.IsSuccess()) {
            return ResultExtensions.AsFailure<(String accountNumber, String accountName, String mobileNumber)>(result.Value);
        }

        return Results.Ok((body.account_number.ToString(), body.account_name, DefaultCustomerAccountNumber));
    
    }

    private async Task<Result<(String accountNumber, String accountName, String mobileNumber)>> CreateBillPaymentMeter(CancellationToken cancellationToken)
    {
            Int32 meterNumber = RandomNumberGenerator.GetInt32(1, 100000);
            String baseAddress = this.SettingsStore.Current.ApiConfiguration.TestHost;
            var body = new
            {
                due_date = DateTime.UtcNow.AddDays(1),
                meter_number = meterNumber,
                customer_name = $"Customer {meterNumber}"
            };
            var content = new StringContent(JsonConvert.SerializeObject(body), Encoding.UTF8, "application/json");
        
            var result = await this.Post($"{baseAddress}/api/developer/patapawaprepay/createmeter", content, cancellationToken);

            if (!result.IsSuccess()) {
                return ResultExtensions.AsFailure<(String accountNumber, String accountName, String mobileNumber)>(result.Value);
            }

            return Results.Ok((body.meter_number.ToString(), body.customer_name, DefaultCustomerAccountNumber));
    }

}

public class ContractResponseX
{
    [JsonProperty("contract_id")]
    public Guid ContractId { get; set; }

    [JsonProperty("contract_reporting_id")]
    public int ContractReportingId { get; set; }

    [JsonProperty("description")]
    public string Description { get; set; } = string.Empty;

    [JsonProperty("estate_id")]
    public Guid EstateId { get; set; }

    [JsonProperty("estate_reporting_id")]
    public int EstateReportingId { get; set; }

    [JsonProperty("operator_id")]
    public Guid OperatorId { get; set; }

    [JsonProperty("operator_name")]
    public string OperatorName { get; set; } = string.Empty;

    [JsonProperty("products")]
    public List<ContractProductX> Products { get; set; } = [];
}

public class ContractProductX
{
    [JsonProperty("display_text")]
    public string DisplayText { get; set; } = string.Empty;

    [JsonProperty("name")]
    public string Name { get; set; } = string.Empty;

    [JsonProperty("product_id")]
    public Guid ProductId { get; set; }

    [JsonProperty("product_reporting_id")]
    public int ProductReportingId { get; set; }

    [JsonProperty("transaction_fees")]
    public List<ContractProductTransactionFeeX> TransactionFees { get; set; } = [];

    [JsonProperty("value")]
    public Decimal? Value { get; set; }

    [JsonProperty("product_type")]
    public ProductType ProductType { get; set; }
}

public class ContractProductTransactionFeeX
{
    [JsonProperty("calculation_type")]
    public CalculationType CalculationType { get; set; }

    [JsonProperty("fee_type")]
    public FeeType FeeType { get; set; }

    [JsonProperty("description")]
    public string Description { get; set; } = string.Empty;

    [JsonProperty("transaction_fee_id")]
    public Guid TransactionFeeId { get; set; }

    [JsonProperty("transaction_fee_reporting_id")]
    public int TransactionFeeReportingId { get; set; }

    [JsonProperty("value")]
    public Decimal Value { get; set; }
}

public enum ProductSubType
{
    NotSet = 0,
    MobileTopup,
    MobileWallet,
    BillPaymentPostPay,
    BillPaymentPrePay,
    Voucher
}

[ExcludeFromCodeCoverage]
public class MerchantResponse
{
    [JsonProperty("estate_id")]
    public Guid EstateId { get; set; }

    [JsonProperty("merchant_id")]
    public Guid MerchantId { get; set; }

    [JsonProperty("merchant_name")]
    public string MerchantName { get; set; } = string.Empty;

    [JsonProperty("opening_hours")]
    public Dictionary<DayOfWeek, OpeningHoursResponse> OpeningHours { get; set; } = [];
}

public class OpeningHoursResponse
{
    [JsonProperty("opening")]
    public string Opening { get; set; } = string.Empty;

    [JsonProperty("closing")]
    public string Closing { get; set; } = string.Empty;
}
