using System.Reflection;
using CentralLogging.Forwarder;
using CentralLogging.Shared;
using TransactionProcessing.ConfigurationService;
using TransactionProcessing.Shared.Extensions;

HostApplicationBuilder builder = Host.CreateApplicationBuilder(args);

bool isIntegrationTest = builder.Environment.IsEnvironment("IntegrationTest");
// Now get the values from the config
IReadOnlySet<IConfigurationProvider> trackedProviders = builder.Configuration.TrackConfigurationProviders(configuration => {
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

builder.Logging.AddSimpleConsole(options =>
{
    options.SingleLine = true;
    options.TimestampFormat = "yyyy-MM-dd HH:mm:ss.fff ";
    options.UseUtcTimestamp = true;
});
FileInfo assemblyFile = new(Assembly.GetExecutingAssembly().Location);
String assemblyDirectory = assemblyFile.Directory!.FullName;
String traceDirectory = Environment.GetEnvironmentVariable("CENTRAL_LOGGING_TRACE_DIRECTORY")
    ?? (OperatingSystem.IsWindows() ? @"C:\home\txnproc\trace" : "/home/txnproc/trace");
builder.Logging.AddProvider(new TraceFileLoggerProvider(traceDirectory, "central-logging-forwarder"));

builder.Services.AddWindowsService(options => options.ServiceName = "Central Logging Forwarder");
builder.Services.Configure<ForwarderOptions>(builder.Configuration.GetSection(ForwarderOptions.SectionName));
builder.Services.AddHttpClient("CentralLogs", client => client.Timeout = TimeSpan.FromSeconds(30));
builder.Services.AddSingleton<ForwarderCheckpointStore>();
builder.Services.AddHostedService<LogForwarderWorker>();

await builder.Build().RunAsync();
