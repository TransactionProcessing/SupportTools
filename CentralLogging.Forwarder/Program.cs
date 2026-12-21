using CentralLogging.Forwarder;
using Microsoft.AspNetCore.Builder;
using NLog;
using NLog.Extensions.Logging;
using System.Reflection;
using TransactionProcessing.ConfigurationService;
using TransactionProcessing.Shared.Extensions;

String traceDirectory = Environment.GetEnvironmentVariable("CENTRAL_LOGGING_TRACE_DIRECTORY")
    ?? (OperatingSystem.IsWindows() ? @"C:\home\txnproc\trace" : "/home/txnproc/trace");
LogManager.Setup().LoadConfigurationFromFile(Path.Combine(AppContext.BaseDirectory, "NLog.config"));
NLog.Config.LoggingConfiguration nlogConfiguration = LogManager.Configuration
    ?? throw new InvalidOperationException("NLog configuration could not be loaded.");
nlogConfiguration.Variables["traceDirectory"] = traceDirectory;
LogManager.ReconfigExistingLoggers();

WebApplicationBuilder builder = WebApplication.CreateBuilder(args);

bool isIntegrationTest = builder.Environment.IsEnvironment("IntegrationTest");
// Now get the values from the config
builder.Configuration.TrackConfigurationProviders(configuration => {
    configuration.AddConfigurationService(options => {
        string? configServiceUrl = Environment.GetEnvironmentVariable("CONFIG_SERVICE_URL");
        string baseAddress = string.IsNullOrWhiteSpace(configServiceUrl)
            ? configuration["ConfigurationHost:BaseAddress"]!
            : configServiceUrl;
        options.BaseAddress = new Uri(baseAddress);
        options.ServiceId = configuration["ConfigurationHost:ServiceId"]!;
        options.ApiKey = configuration["ConfigurationHost:ApiKey"]!;

        if (isIntegrationTest) {
            options.HttpClient = new HttpClient(new HttpClientHandler {
                                                                          ServerCertificateCustomValidationCallback = (message, cert, chain, errors) => true
                                                                      });
        }
    });

    configuration.AddInMemoryCollection(new Dictionary<string, string?> {
                                                                            ["HealthMonitoring:Service:Version"] =
                                                                                Assembly.GetEntryAssembly()?.GetName().Version?.ToString() ?? "0.0.0.0"
                                                                        });

    // Add any other sources you want the endpoint to include here.

});
builder.Configuration.AddEnvironmentVariables();

builder.Logging.ClearProviders();
builder.Logging.AddNLog(new NLogProviderOptions
{
    RemoveLoggerFactoryFilter = true
});

builder.Services.AddWindowsService(options => options.ServiceName = "Central Logging Forwarder");
builder.Services.Configure<ForwarderOptions>(builder.Configuration.GetSection(ForwarderOptions.SectionName));
builder.Services.AddHttpClient("CentralLogs", client => client.Timeout = TimeSpan.FromSeconds(30));
builder.Services.AddSingleton<ForwarderCheckpointStore>();
builder.Services.AddHostedService<LogForwarderWorker>();

try
{
    await builder.Build().RunAsync();
}
finally
{
    LogManager.Shutdown();
}
