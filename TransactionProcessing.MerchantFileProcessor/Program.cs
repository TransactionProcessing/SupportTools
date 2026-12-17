using TransactionProcessing.ClientProxyBase;
using FileProcessor.Client;
using HealthChecks.UI.Client;
using HealthMonitoring.Client;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Data.Sqlite;
using NLog;
using NLog.Extensions.Logging;
using SecurityService.Client;
using TransactionProcessing.Shared.Serialisation;
using System.Reflection;
using TransactionProcessing.MerchantFileProcessor;
using TransactionProcessing.MerchantFileProcessor.Clients;
using TransactionProcessing.MerchantFileProcessor.Configuration;
using TransactionProcessing.MerchantFileProcessor.FileBuilding;
using TransactionProcessing.MerchantFileProcessor.Persistence;
using TransactionProcessing.MerchantFileProcessor.Reporting;
using TransactionProcessing.MerchantFileProcessor.Services;
using TransactionProcessor.Client;
using TransactionProcessing.CertificateDefaults;
using SharedLogger = TransactionProcessing.Shared.Logger.Logger;

var convertVacuum = args.Contains("--enable-incremental-vacuum");
args = args.Where(arg => arg != "--enable-incremental-vacuum").ToArray();
var environmentName = Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT")
                      ?? Environment.GetEnvironmentVariable("DOTNET_ENVIRONMENT")
                      ?? Environments.Production;
var contentRoot = AppContext.BaseDirectory;
var nlogConfigPath = Path.Combine(contentRoot, "NLog.config");

var bootstrapLogger = LogManager.Setup()
    .LoadConfigurationFromFile(nlogConfigPath)
    .GetCurrentClassLogger();

try
{
    var builder = WebApplication.CreateBuilder(new WebApplicationOptions
    {
        Args = args,
        ContentRootPath = contentRoot,
        EnvironmentName = environmentName
    });

    builder.Configuration.Sources.Clear();
    builder.Configuration
        .SetBasePath(contentRoot)
        .AddJsonFile("appsettings.json", optional: true, reloadOnChange: true)
        .AddJsonFile($"appsettings.{builder.Environment.EnvironmentName}.json", optional: true, reloadOnChange: true)
        .AddJsonFile("merchant-processing.bootstrap.json", optional: true, reloadOnChange: true)
        .AddEnvironmentVariables()
        .AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["HealthMonitoring:Service:Version"] = Assembly.GetEntryAssembly()?.GetName().Version?.ToString() ?? "0.0.0.0"
        })
        .AddCommandLine(args);

    builder.WebHost.UseConfiguration(builder.Configuration);


    builder.WebHost.ConfigureTransactionProcessingHttps();
    builder.WebHost.ConfigureKestrel(options =>
    {
        options.ListenAnyIP(9601, listenOptions => listenOptions.UseHttps());
    });

    var frameworkLoggingOptions = builder.Configuration
        .GetSection(FrameworkLoggingOptions.SectionName)
        .Get<FrameworkLoggingOptions>() ?? new FrameworkLoggingOptions();

    builder.Logging.ClearProviders();
    builder.Logging.SetMinimumLevel(Microsoft.Extensions.Logging.LogLevel.Information);
    builder.Logging.AddFilter((category, level) => ShouldLogCategory(category, level, frameworkLoggingOptions));
    builder.Logging.AddNLog(new NLogProviderOptions
    {
        RemoveLoggerFactoryFilter = false
    });

    builder.Services.AddWindowsService(options =>
    {
        options.ServiceName = "Merchant File Processor";
    });

    builder.Services.AddSingleton(frameworkLoggingOptions);
    builder.Services.AddSingleton<IMerchantProcessingConfigurationState, MerchantProcessingConfigurationState>();
    builder.Services.AddSingleton<IMerchantProcessingConfigurationStore, MerchantProcessingConfigurationStore>();

    builder.Services.AddSingleton<Func<string, string>>(sp =>
    {
        var apiConfiguration = sp.GetRequiredService<IConfiguration>().GetSection("ApiConfiguration");
        var processingState = sp.GetRequiredService<IMerchantProcessingConfigurationState>();

        return configSetting =>
        {
            if (string.IsNullOrWhiteSpace(configSetting))
            {
                return string.Empty;
            }

            if (processingState.IsLoaded && (configSetting.Equals("SecurityService", StringComparison.OrdinalIgnoreCase) ||
                configSetting.Equals("TransactionProcessorApi", StringComparison.OrdinalIgnoreCase) ||
                configSetting.Equals("FileProcessorApi", StringComparison.OrdinalIgnoreCase)))
            {
                return processingState.Current.ServiceEndpoints.Resolve(configSetting);
            }

            var child = apiConfiguration.GetChildren()
                .FirstOrDefault(c => string.Equals(c.Key, configSetting, StringComparison.OrdinalIgnoreCase));

            return child?.Value ?? string.Empty;
        };
    });

    var configuredConnectionString = builder.Configuration.GetConnectionString("MerchantFileProcessor");

    if (string.IsNullOrWhiteSpace(configuredConnectionString))
    {
        throw new InvalidOperationException("ConnectionStrings:MerchantFileProcessor must be configured.");
    }

    var connectionString = BuildConnectionString(configuredConnectionString, contentRoot);

    if (convertVacuum)
    {
        using var maintenance = new SqliteConnection(connectionString);
        maintenance.Open();
        using var command = maintenance.CreateCommand();
        command.CommandText = "PRAGMA auto_vacuum";
        if (Convert.ToInt32(command.ExecuteScalar()) != 2)
        {
            command.CommandText = "PRAGMA auto_vacuum = INCREMENTAL";
            command.ExecuteNonQuery();
            command.CommandText = "VACUUM";
            command.ExecuteNonQuery();
        }
        Console.WriteLine("Incremental auto-vacuum enabled.");
        return;
    }

    var historyOptions = builder.Configuration.GetSection("HistoryRetention").Get<HistoryRetentionOptions>() ?? new();
    historyOptions.Validate();
    builder.Services.AddSingleton(historyOptions);
    builder.Services.AddSingleton<HistoryArchiveStore>();
    builder.Services.AddHostedService<HistoryRetentionWorker>();

    builder.Services.AddHttpClient();
    builder.Services.AddHttpContextAccessor();
    builder.Services.AddRazorComponents();
    builder.Services.AddDbContextFactory<MerchantFileProcessorDbContext>(options =>
        options.UseSqlite(connectionString));
    builder.Services.RegisterHttpClient<IFileProcessorClient, FileProcessorClient>();
    builder.Services.RegisterHttpClient<ISecurityServiceClient, SecurityServiceClient>();
    builder.Services.RegisterHttpClient<ITransactionProcessorClient, TransactionProcessorClient>();
    builder.Services.AddSingleton<Func<ISecurityServiceClient>>(sp => () => sp.GetRequiredService<ISecurityServiceClient>());
    builder.Services.AddSingleton<Func<ITransactionProcessorClient>>(sp => () => sp.GetRequiredService<ITransactionProcessorClient>());
    builder.Services.AddSingleton<Func<IFileProcessorClient>>(sp => () => sp.GetRequiredService<IFileProcessorClient>());
    builder.Services.AddSingleton<IAccessTokenProvider, SharedAccessTokenProvider>();
    builder.Services.AddSingleton<ITransactionGenerator, RandomTransactionGenerator>();
    builder.Services.AddSingleton<IFileStatusStore, FileStatusStore>();
    builder.Services.AddSingleton<IFileStatusReportService, FileStatusReportService>();
    builder.Services.AddTransient<IMerchantContractDataClient, MerchantContractDataClient>();
    builder.Services.AddTransient<IMerchantDepositClient, MerchantDepositClient>();
    builder.Services.AddTransient<ITransactionFileBuilder, DelimitedTransactionFileBuilder>();
    builder.Services.AddTransient<ITransactionFileBuilder, JsonTransactionFileBuilder>();
    builder.Services.AddTransient<ITransactionFileGenerationService, TransactionFileGenerationService>();
    builder.Services.AddTransient<IFileProcessingClient, FileProcessingClient>();
    builder.Services.AddTransient<IMerchantProcessingService, MerchantProcessingService>();
    builder.Services.AddHostedService<Worker>();
    builder.Services.AddHostedService<FileStatusPollingWorker>();

    builder.Services.AddSingleton<IStringSerialiser, SystemTextJsonSerializer>();
    builder.Services.AddSingleton<Func<Object, String>>(_ => obj => StringSerialiser.Serialise(obj));
    builder.Services.AddSingleton<Func<String, Type, Object>>(_ => (str, type) => StringSerialiser.DeserializeObject<Object>(str, type));
    var serialiserSettings = SystemTextJsonSerializer.GetDefaultJsonSerializerOptions();
    builder.Services.AddSingleton(serialiserSettings);
    builder.Services.AddSingleton<IOperationsDashboardService, OperationsDashboardService>();

    builder.Services.AddHealthChecks();
    builder.Services.AddHealthMonitoringRegistration(builder.Configuration);

    var app = builder.Build();

    using (var scope = app.Services.CreateScope())
    {
        LogManager.Setup().LoadConfigurationFromFile("NLog.config");
        NLog.Logger logger = LogManager.GetLogger("merchantfileprocessor");
        SharedLogger.Initialise(logger, "merchantfileprocessor");

        var serialiser = scope.ServiceProvider.GetRequiredService<IStringSerialiser>();
        StringSerialiser.Initialise(serialiser);

        var dbContextFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<MerchantFileProcessorDbContext>>();
        await using var dbContext = await dbContextFactory.CreateDbContextAsync();
        await dbContext.Database.OpenConnectionAsync();
        var connection = (SqliteConnection)dbContext.Database.GetDbConnection();
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT count(*) FROM sqlite_schema WHERE type = 'table' AND name NOT LIKE 'sqlite_%'";
            if (Convert.ToInt64(await command.ExecuteScalarAsync()) == 0)
            {
                command.CommandText = "PRAGMA auto_vacuum = INCREMENTAL";
                await command.ExecuteNonQueryAsync();
            }
        }
        await dbContext.Database.EnsureCreatedAsync();
        await EnsurePersistenceSchemaAsync(dbContext, CancellationToken.None);

        var configurationStore = scope.ServiceProvider.GetRequiredService<IMerchantProcessingConfigurationStore>();
        await configurationStore.GetCurrentSnapshotAsync(CancellationToken.None);
    }

    var appSettingsPath = Path.Combine(contentRoot, "appsettings.json");
    if (!File.Exists(appSettingsPath))
    {
        SharedLogger.LogWarning($"appsettings.json was not found at {appSettingsPath}. Using environment-specific configuration and environment variables.");
    }

    app.UseStaticFiles();
    app.UseAntiforgery();
    app.MapReportingEndpoints();
    app.MapConfigurationManagementEndpoints();
    app.MapRazorComponents<App>();

    app.MapHealthChecks("health",
        new HealthCheckOptions
        {
            Predicate = _ => true,
            ResponseWriter = TransactionProcessing.Shared.HealthChecks.HealthCheckMiddleware.WriteResponse
        });
    app.MapHealthChecks("healthui",
        new HealthCheckOptions
        {
            Predicate = _ => true,
            ResponseWriter = UIResponseWriter.WriteHealthCheckUIResponse
        });

    await app.RunAsync();
}
catch (Exception ex)
{
    bootstrapLogger.Error(ex, "Merchant file processor terminated unexpectedly.");
    throw;
}
finally
{
    LogManager.Shutdown();
}

static string BuildConnectionString(string configuredConnectionString, string contentRoot)
{
    const string dataSourcePrefix = "Data Source=";

    if (!configuredConnectionString.StartsWith(dataSourcePrefix, StringComparison.OrdinalIgnoreCase) &&
        !Path.IsPathRooted(configuredConnectionString))
    {
        configuredConnectionString = Path.Combine(contentRoot, configuredConnectionString);
    }

    if (!configuredConnectionString.StartsWith(dataSourcePrefix, StringComparison.OrdinalIgnoreCase))
    {
        return $"{dataSourcePrefix}{configuredConnectionString}";
    }

    var filePath = configuredConnectionString[dataSourcePrefix.Length..].Trim();

    if (Path.IsPathRooted(filePath))
    {
        return configuredConnectionString;
    }

    return $"{dataSourcePrefix}{Path.Combine(contentRoot, filePath)}";
}

static bool ShouldLogCategory(
    string? category,
    Microsoft.Extensions.Logging.LogLevel level,
    FrameworkLoggingOptions frameworkLoggingOptions)
{
    if (level < Microsoft.Extensions.Logging.LogLevel.Information)
    {
        return false;
    }

    if (string.IsNullOrWhiteSpace(category))
    {
        return true;
    }

    if (category.StartsWith("Microsoft.EntityFrameworkCore.Database.Command", StringComparison.OrdinalIgnoreCase))
    {
        return frameworkLoggingOptions.EnableEfCoreCommandTrace ||
               level >= Microsoft.Extensions.Logging.LogLevel.Warning;
    }

    if (category.StartsWith("System.Net.Http.HttpClient", StringComparison.OrdinalIgnoreCase))
    {
        return frameworkLoggingOptions.EnableHttpClientTrace ||
               level >= Microsoft.Extensions.Logging.LogLevel.Warning;
    }

    return true;
}

static async Task EnsurePersistenceSchemaAsync(MerchantFileProcessorDbContext dbContext, CancellationToken cancellationToken)
{
    var existingColumns = await GetExistingColumnsAsync(dbContext, cancellationToken);
    await EnsureFileSendSchemaAsync(dbContext, existingColumns, cancellationToken);
    await EnsureMerchantProcessingSchemaAsync(dbContext, cancellationToken);
}

static async Task EnsureFileSendSchemaAsync(
    MerchantFileProcessorDbContext dbContext,
    ISet<string> existingColumns,
    CancellationToken cancellationToken)
{
    foreach (var (columnName, sql) in new[]
    {
        ("MerchantName", "ALTER TABLE FileSendRecords ADD COLUMN MerchantName TEXT NULL;"),
        ("ContractName", "ALTER TABLE FileSendRecords ADD COLUMN ContractName TEXT NULL;"),
        ("FileContent", "ALTER TABLE FileSendRecords ADD COLUMN FileContent TEXT NULL;"),
        ("EstateId", "ALTER TABLE FileSendRecords ADD COLUMN EstateId TEXT NULL;"),
        ("FileProcessorFileId", "ALTER TABLE FileSendRecords ADD COLUMN FileProcessorFileId TEXT NULL;"),
        ("ProcessingCompleted", "ALTER TABLE FileSendRecords ADD COLUMN ProcessingCompleted INTEGER NOT NULL DEFAULT 0;"),
        ("LastStatusCheckUtc", "ALTER TABLE FileSendRecords ADD COLUMN LastStatusCheckUtc TEXT NULL;"),
        ("ScheduledRunUtc", "ALTER TABLE FileSendRecords ADD COLUMN ScheduledRunUtc TEXT NOT NULL DEFAULT '0001-01-01T00:00:00+00:00';")
    })
    {
        await EnsureColumnAsync(dbContext, existingColumns, columnName, cancellationToken);
    }

    await dbContext.Database.ExecuteSqlRawAsync(
        """
        CREATE TABLE IF NOT EXISTS FileSendRecordLineStatuses (
            Id INTEGER NOT NULL CONSTRAINT PK_FileSendRecordLineStatuses PRIMARY KEY AUTOINCREMENT,
            FileSendRecordId INTEGER NOT NULL,
            LineNumber INTEGER NOT NULL,
            LineData TEXT NULL,
            ProcessingStatus TEXT NOT NULL,
            RejectionReason TEXT NULL,
            TransactionId TEXT NULL,
            UpdatedUtc TEXT NOT NULL,
            CONSTRAINT FK_FileSendRecordLineStatuses_FileSendRecords_FileSendRecordId
                FOREIGN KEY (FileSendRecordId) REFERENCES FileSendRecords (Id) ON DELETE CASCADE
        );
        """,
        cancellationToken);

    await dbContext.Database.ExecuteSqlRawAsync(
        "CREATE UNIQUE INDEX IF NOT EXISTS IX_FileSendRecordLineStatuses_FileSendRecordId_LineNumber ON FileSendRecordLineStatuses (FileSendRecordId, LineNumber);",
        cancellationToken);
}

static async Task EnsureMerchantProcessingSchemaAsync(
    MerchantFileProcessorDbContext dbContext,
    CancellationToken cancellationToken)
{
    await EnsureMerchantProcessingCoreTablesAsync(dbContext, cancellationToken);
    await EnsureMerchantProcessingProfileTablesAsync(dbContext, cancellationToken);
    await EnsureMerchantProcessingMerchantTablesAsync(dbContext, cancellationToken);
    await EnsureMerchantProcessingIndexesAsync(dbContext, cancellationToken);
}

static async Task EnsureMerchantProcessingCoreTablesAsync(
    MerchantFileProcessorDbContext dbContext,
    CancellationToken cancellationToken)
{
    await dbContext.Database.ExecuteSqlRawAsync(
        """
        CREATE TABLE IF NOT EXISTS MerchantProcessingServiceEndpointsRecords (
            Id INTEGER NOT NULL CONSTRAINT PK_MerchantProcessingServiceEndpointsRecords PRIMARY KEY,
            SecurityService TEXT NOT NULL,
            TransactionProcessorApi TEXT NOT NULL,
            FileProcessorApi TEXT NOT NULL,
            UpdatedUtc TEXT NOT NULL
        );
        """, cancellationToken);
    await dbContext.Database.ExecuteSqlRawAsync(
        """
        CREATE TABLE IF NOT EXISTS MerchantProcessingAuthenticationRecords (
            Id INTEGER NOT NULL CONSTRAINT PK_MerchantProcessingAuthenticationRecords PRIMARY KEY,
            ClientId TEXT NOT NULL,
            ClientSecret TEXT NOT NULL,
            Scope TEXT NULL,
            Audience TEXT NULL,
            UpdatedUtc TEXT NOT NULL
        );
        """,
        cancellationToken);
    await dbContext.Database.ExecuteSqlRawAsync(
        """
        CREATE TABLE IF NOT EXISTS MerchantProcessingFileProcessingRecords (
            Id INTEGER NOT NULL CONSTRAINT PK_MerchantProcessingFileProcessingRecords PRIMARY KEY,
            UserId TEXT NOT NULL,
            UpdatedUtc TEXT NOT NULL
        );
        """,
        cancellationToken);
    await dbContext.Database.ExecuteSqlRawAsync(
        """
        CREATE TABLE IF NOT EXISTS MerchantProcessingTransactionGenerationRecords (
            Id INTEGER NOT NULL CONSTRAINT PK_MerchantProcessingTransactionGenerationRecords PRIMARY KEY,
            MinimumTransactionsPerContract INTEGER NOT NULL,
            MaximumTransactionsPerContract INTEGER NOT NULL,
            UpdatedUtc TEXT NOT NULL
        );
        """,
        cancellationToken);
    await dbContext.Database.ExecuteSqlRawAsync(
        """
        CREATE TABLE IF NOT EXISTS MerchantProcessingFileStatusPollingRecords (
            Id INTEGER NOT NULL CONSTRAINT PK_MerchantProcessingFileStatusPollingRecords PRIMARY KEY,
            PollIntervalSeconds INTEGER NOT NULL,
            UpdatedUtc TEXT NOT NULL
        );
        """,
        cancellationToken);
    await dbContext.Database.ExecuteSqlRawAsync(
        """
        CREATE TABLE IF NOT EXISTS MerchantProcessingMerchantScanRecords (
            Id INTEGER NOT NULL CONSTRAINT PK_MerchantProcessingMerchantScanRecords PRIMARY KEY,
            MerchantScanIntervalSeconds INTEGER NOT NULL,
            UpdatedUtc TEXT NOT NULL
        );
        """,
        cancellationToken);
}

static async Task EnsureMerchantProcessingProfileTablesAsync(
    MerchantFileProcessorDbContext dbContext,
    CancellationToken cancellationToken)
{
    await dbContext.Database.ExecuteSqlRawAsync(
        """
        CREATE TABLE IF NOT EXISTS MerchantProcessingFileProfiles (
            Id INTEGER NOT NULL CONSTRAINT PK_MerchantProcessingFileProfiles PRIMARY KEY AUTOINCREMENT,
            SortOrder INTEGER NOT NULL,
            FileProfileId TEXT NOT NULL,
            FileProcessorFileProfileId TEXT NOT NULL,
            Format TEXT NOT NULL,
            FileExtension TEXT NOT NULL,
            FileNamePattern TEXT NULL,
            ContentType TEXT NULL,
            Delimiter TEXT NULL,
            IncludeHeader INTEGER NOT NULL,
            WriteIndented INTEGER NOT NULL,
            RootPropertyName TEXT NULL,
            UpdatedUtc TEXT NOT NULL
        );
        """,
        cancellationToken);
    await dbContext.Database.ExecuteSqlRawAsync(
        """
        CREATE TABLE IF NOT EXISTS MerchantProcessingFileProfileFields (
            Id INTEGER NOT NULL CONSTRAINT PK_MerchantProcessingFileProfileFields PRIMARY KEY AUTOINCREMENT,
            FileProfileRecordId INTEGER NOT NULL,
            SortOrder INTEGER NOT NULL,
            Name TEXT NOT NULL,
            Source TEXT NULL,
            Format TEXT NULL,
            Value TEXT NULL,
            UpdatedUtc TEXT NOT NULL,
            CONSTRAINT FK_MerchantProcessingFileProfileFields_MerchantProcessingFileProfiles_FileProfileRecordId
                FOREIGN KEY (FileProfileRecordId) REFERENCES MerchantProcessingFileProfiles (Id) ON DELETE CASCADE
        );
        """,
        cancellationToken);
    await dbContext.Database.ExecuteSqlRawAsync(
        """
        CREATE TABLE IF NOT EXISTS MerchantProcessingFileProfileHeaderFields (
            Id INTEGER NOT NULL CONSTRAINT PK_MerchantProcessingFileProfileHeaderFields PRIMARY KEY AUTOINCREMENT,
            FileProfileRecordId INTEGER NOT NULL,
            SortOrder INTEGER NOT NULL,
            Name TEXT NOT NULL,
            Source TEXT NULL,
            Format TEXT NULL,
            Value TEXT NULL,
            UpdatedUtc TEXT NOT NULL,
            CONSTRAINT FK_MerchantProcessingFileProfileHeaderFields_MerchantProcessingFileProfiles_FileProfileRecordId
                FOREIGN KEY (FileProfileRecordId) REFERENCES MerchantProcessingFileProfiles (Id) ON DELETE CASCADE
        );
        """,
        cancellationToken);
    await dbContext.Database.ExecuteSqlRawAsync(
        """
        CREATE TABLE IF NOT EXISTS MerchantProcessingFileProfileTrailerFields (
            Id INTEGER NOT NULL CONSTRAINT PK_MerchantProcessingFileProfileTrailerFields PRIMARY KEY AUTOINCREMENT,
            FileProfileRecordId INTEGER NOT NULL,
            SortOrder INTEGER NOT NULL,
            Name TEXT NOT NULL,
            Source TEXT NULL,
            Format TEXT NULL,
            Value TEXT NULL,
            UpdatedUtc TEXT NOT NULL,
            CONSTRAINT FK_MerchantProcessingFileProfileTrailerFields_MerchantProcessingFileProfiles_FileProfileRecordId
                FOREIGN KEY (FileProfileRecordId) REFERENCES MerchantProcessingFileProfiles (Id) ON DELETE CASCADE
        );
        """,
        cancellationToken);
}

static async Task EnsureMerchantProcessingMerchantTablesAsync(
    MerchantFileProcessorDbContext dbContext,
    CancellationToken cancellationToken)
{
    await dbContext.Database.ExecuteSqlRawAsync(
        """
        CREATE TABLE IF NOT EXISTS MerchantRunRecords (
            Id INTEGER NOT NULL CONSTRAINT PK_MerchantRunRecords PRIMARY KEY AUTOINCREMENT,
            RunId TEXT NOT NULL,
            MerchantId TEXT NOT NULL,
            MerchantName TEXT NULL,
            ScheduledRunUtc TEXT NOT NULL,
            Status TEXT NOT NULL,
            ErrorMessage TEXT NULL,
            CompletedUtc TEXT NOT NULL
        );
        """,
        cancellationToken);
    await dbContext.Database.ExecuteSqlRawAsync(
        """
        CREATE TABLE IF NOT EXISTS MerchantProcessingContractDefinitions (
            Id INTEGER NOT NULL CONSTRAINT PK_MerchantProcessingContractDefinitions PRIMARY KEY AUTOINCREMENT,
            SortOrder INTEGER NOT NULL,
            ContractId TEXT NOT NULL,
            FileProfileId TEXT NOT NULL,
            UpdatedUtc TEXT NOT NULL
        );
        """,
        cancellationToken);
    await dbContext.Database.ExecuteSqlRawAsync(
        """
        CREATE TABLE IF NOT EXISTS MerchantProcessingMerchants (
            Id INTEGER NOT NULL CONSTRAINT PK_MerchantProcessingMerchants PRIMARY KEY AUTOINCREMENT,
            SortOrder INTEGER NOT NULL,
            Name TEXT NOT NULL,
            Enabled INTEGER NOT NULL,
            EstateId TEXT NOT NULL,
            MerchantId TEXT NOT NULL,
            RunAtUtc TEXT NOT NULL,
            UpdatedUtc TEXT NOT NULL
        );
        """,
        cancellationToken);
    await dbContext.Database.ExecuteSqlRawAsync(
        """
        CREATE TABLE IF NOT EXISTS MerchantProcessingMerchantRunTimes (
            Id INTEGER NOT NULL CONSTRAINT PK_MerchantProcessingMerchantRunTimes PRIMARY KEY AUTOINCREMENT,
            MerchantRecordId INTEGER NOT NULL,
            SortOrder INTEGER NOT NULL,
            RunTimeUtc TEXT NOT NULL,
            UpdatedUtc TEXT NOT NULL,
            CONSTRAINT FK_MerchantProcessingMerchantRunTimes_MerchantProcessingMerchants_MerchantRecordId
                FOREIGN KEY (MerchantRecordId) REFERENCES MerchantProcessingMerchants (Id) ON DELETE CASCADE
        );
        """,
        cancellationToken);
    await dbContext.Database.ExecuteSqlRawAsync(
        """
        CREATE TABLE IF NOT EXISTS MerchantProcessingConfigurationRecords (
            Id INTEGER NOT NULL CONSTRAINT PK_MerchantProcessingConfigurationRecords PRIMARY KEY AUTOINCREMENT,
            ConfigurationJson TEXT NOT NULL,
            UpdatedUtc TEXT NOT NULL
        );
        """,
        cancellationToken);
}

static async Task EnsureMerchantProcessingIndexesAsync(
    MerchantFileProcessorDbContext dbContext,
    CancellationToken cancellationToken)
{
    await dbContext.Database.ExecuteSqlRawAsync(
        "CREATE INDEX IF NOT EXISTS IX_MerchantRunRecords_MerchantId_ScheduledRunUtc_CompletedUtc ON MerchantRunRecords (MerchantId, ScheduledRunUtc, CompletedUtc);",
        cancellationToken);
    await dbContext.Database.ExecuteSqlRawAsync(
        "CREATE UNIQUE INDEX IF NOT EXISTS IX_MerchantProcessingFileProfiles_FileProfileId ON MerchantProcessingFileProfiles (FileProfileId);",
        cancellationToken);
    await dbContext.Database.ExecuteSqlRawAsync(
        "CREATE INDEX IF NOT EXISTS IX_MerchantProcessingFileProfileFields_FileProfileRecordId_SortOrder ON MerchantProcessingFileProfileFields (FileProfileRecordId, SortOrder);",
        cancellationToken);
    await dbContext.Database.ExecuteSqlRawAsync(
        "CREATE INDEX IF NOT EXISTS IX_MerchantProcessingFileProfileHeaderFields_FileProfileRecordId_SortOrder ON MerchantProcessingFileProfileHeaderFields (FileProfileRecordId, SortOrder);",
        cancellationToken);
    await dbContext.Database.ExecuteSqlRawAsync(
        "CREATE INDEX IF NOT EXISTS IX_MerchantProcessingFileProfileTrailerFields_FileProfileRecordId_SortOrder ON MerchantProcessingFileProfileTrailerFields (FileProfileRecordId, SortOrder);",
        cancellationToken);
    await dbContext.Database.ExecuteSqlRawAsync(
        "CREATE UNIQUE INDEX IF NOT EXISTS IX_MerchantProcessingContractDefinitions_ContractId ON MerchantProcessingContractDefinitions (ContractId);",
        cancellationToken);
    await dbContext.Database.ExecuteSqlRawAsync(
        "CREATE UNIQUE INDEX IF NOT EXISTS IX_MerchantProcessingMerchants_MerchantId ON MerchantProcessingMerchants (MerchantId);",
        cancellationToken);
    await dbContext.Database.ExecuteSqlRawAsync(
        "CREATE INDEX IF NOT EXISTS IX_MerchantProcessingMerchantRunTimes_MerchantRecordId_SortOrder ON MerchantProcessingMerchantRunTimes (MerchantRecordId, SortOrder);",
        cancellationToken);
}

static async Task<HashSet<string>> GetExistingColumnsAsync(MerchantFileProcessorDbContext dbContext, CancellationToken cancellationToken)
{
    var existingColumns = await dbContext.Database
        .SqlQueryRaw<string>("SELECT name AS Value FROM pragma_table_info('FileSendRecords');")
        .ToListAsync(cancellationToken);

    return new HashSet<string>(existingColumns, StringComparer.OrdinalIgnoreCase);
}

static async Task EnsureColumnAsync(
    MerchantFileProcessorDbContext dbContext,
    ISet<string> existingColumns,
    string columnName,
    CancellationToken cancellationToken)
{
    if (!existingColumns.Contains(columnName))
    {
        await ExecuteColumnSqlAsync(dbContext, columnName, cancellationToken);
    }
}

static async Task ExecuteColumnSqlAsync(
    MerchantFileProcessorDbContext dbContext,
    string columnName,
    CancellationToken cancellationToken)
{
    switch (columnName)
    {
        case "MerchantName":
            await dbContext.Database.ExecuteSqlRawAsync("ALTER TABLE FileSendRecords ADD COLUMN MerchantName TEXT NULL;", cancellationToken);
            return;
        case "ContractName":
            await dbContext.Database.ExecuteSqlRawAsync("ALTER TABLE FileSendRecords ADD COLUMN ContractName TEXT NULL;", cancellationToken);
            return;
        case "FileContent":
            await dbContext.Database.ExecuteSqlRawAsync("ALTER TABLE FileSendRecords ADD COLUMN FileContent TEXT NULL;", cancellationToken);
            return;
        case "EstateId":
            await dbContext.Database.ExecuteSqlRawAsync("ALTER TABLE FileSendRecords ADD COLUMN EstateId TEXT NULL;", cancellationToken);
            return;
        case "FileProcessorFileId":
            await dbContext.Database.ExecuteSqlRawAsync("ALTER TABLE FileSendRecords ADD COLUMN FileProcessorFileId TEXT NULL;", cancellationToken);
            return;
        case "ProcessingCompleted":
            await dbContext.Database.ExecuteSqlRawAsync("ALTER TABLE FileSendRecords ADD COLUMN ProcessingCompleted INTEGER NOT NULL DEFAULT 0;", cancellationToken);
            return;
        case "LastStatusCheckUtc":
            await dbContext.Database.ExecuteSqlRawAsync("ALTER TABLE FileSendRecords ADD COLUMN LastStatusCheckUtc TEXT NULL;", cancellationToken);
            return;
        case "ScheduledRunUtc":
            await dbContext.Database.ExecuteSqlRawAsync("ALTER TABLE FileSendRecords ADD COLUMN ScheduledRunUtc TEXT NOT NULL DEFAULT '0001-01-01T00:00:00+00:00';", cancellationToken);
            return;
        default:
            throw new InvalidOperationException($"Unsupported FileSendRecords column '{columnName}'.");
    }
}
