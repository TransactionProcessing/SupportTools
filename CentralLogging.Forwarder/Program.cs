using System.Reflection;
using CentralLogging.Forwarder;
using CentralLogging.Shared;

HostApplicationBuilder builder = Host.CreateApplicationBuilder(args);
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
builder.Configuration
    .SetBasePath(assemblyDirectory)
    .AddJsonFile("appsettings.json", optional: true, reloadOnChange: true)
    .AddJsonFile($"appsettings.{builder.Environment.EnvironmentName}.json", optional: true, reloadOnChange: true)
    .AddEnvironmentVariables()
    .AddCommandLine(args);
builder.Services.AddWindowsService(options => options.ServiceName = "Central Logging Forwarder");
builder.Services.Configure<ForwarderOptions>(builder.Configuration.GetSection(ForwarderOptions.SectionName));
builder.Services.AddHttpClient("CentralLogs", client => client.Timeout = TimeSpan.FromSeconds(30));
builder.Services.AddSingleton<ForwarderCheckpointStore>();
builder.Services.AddHostedService<LogForwarderWorker>();

await builder.Build().RunAsync();
