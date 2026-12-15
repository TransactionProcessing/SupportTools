namespace TransactionProcessing.MerchantFileProcessor.Configuration;

public sealed class ServiceEndpointOptions
{
    public string SecurityService { get; set; } = string.Empty;
    public string TransactionProcessorApi { get; set; } = string.Empty;
    public string FileProcessorApi { get; set; } = string.Empty;

    public string Resolve(string key) => key.ToLowerInvariant() switch
    {
        "securityservice" => SecurityService,
        "transactionprocessorapi" => TransactionProcessorApi,
        "fileprocessorapi" => FileProcessorApi,
        _ => string.Empty
    };

    public static bool IsValidUrl(string? value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) &&
        (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp) &&
        !string.IsNullOrWhiteSpace(uri.Host) && string.IsNullOrEmpty(uri.UserInfo) &&
        string.IsNullOrEmpty(uri.Query) && string.IsNullOrEmpty(uri.Fragment);
}
