using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using TransactionProcessing.MerchantFileProcessor.Configuration;
using TransactionProcessing.MerchantFileProcessor.Persistence;
using Xunit;

namespace TransactionProcessing.MerchantFileProcessor.Tests;

public sealed class ServiceEndpointsStoreTests
{
    [Fact]
    public async Task Existing_database_uses_legacy_urls_until_saved_and_persists_changes()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var dbOptions = new DbContextOptionsBuilder<MerchantFileProcessorDbContext>().UseSqlite(connection).Options;
        var factory = new ContextFactory(dbOptions);
        await using (var db = factory.CreateDbContext())
            await db.Database.EnsureCreatedAsync();

        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ApiConfiguration:SecurityService"] = "https://security.example",
            ["ApiConfiguration:TransactionProcessorApi"] = "https://transactions.example",
            ["ApiConfiguration:FileProcessorApi"] = "https://files.example"
        }).Build();
        var store = new MerchantProcessingConfigurationStore(factory, config, new MerchantProcessingConfigurationState(), new JsonSerializerOptions());
        var options = new MerchantProcessingOptions
        {
            Authentication = new AuthenticationOptions { ClientId = "client", ClientSecret = "secret" },
            FileProcessing = new FileProcessingOptions { UserId = Guid.NewGuid().ToString() },
            FileProfiles = [new FileProfileOptions
            {
                FileProfileId = "profile", FileProcessorFileProfileId = Guid.NewGuid().ToString(),
                Fields = [new FileFieldOptions { Name = "field", Value = "value" }]
            }],
            ContractDefinitions = [new ContractDefinitionOptions { ContractId = "contract", FileProfileId = "profile" }]
        };
        await store.SaveAsync(options, CancellationToken.None);
        await using (var db = factory.CreateDbContext())
            await db.Database.ExecuteSqlRawAsync("DELETE FROM MerchantProcessingServiceEndpointsRecords");

        var reloaded = new MerchantProcessingConfigurationStore(factory, config, new MerchantProcessingConfigurationState(), new JsonSerializerOptions());
        var snapshot = await reloaded.GetCurrentSnapshotAsync(CancellationToken.None);
        Assert.Equal("https://security.example", snapshot.Options.ServiceEndpoints.SecurityService);
        snapshot.Options.ServiceEndpoints.SecurityService = "https://new-security.example";
        await reloaded.SaveAsync(snapshot.Options, CancellationToken.None);

        var finalStore = new MerchantProcessingConfigurationStore(factory, config, new MerchantProcessingConfigurationState(), new JsonSerializerOptions());
        var final = await finalStore.GetCurrentSnapshotAsync(CancellationToken.None);
        Assert.Equal("https://new-security.example", final.Options.ServiceEndpoints.SecurityService);
        Assert.Equal("https://files.example", final.Options.ServiceEndpoints.FileProcessorApi);
    }

    private sealed class ContextFactory(DbContextOptions<MerchantFileProcessorDbContext> options)
        : IDbContextFactory<MerchantFileProcessorDbContext>
    {
        public MerchantFileProcessorDbContext CreateDbContext() => new(options);
    }

    [Theory]
    [InlineData("https://service.example", true)]
    [InlineData("http://localhost:5001", true)]
    [InlineData("/relative", false)]
    [InlineData("https://user:password@service.example", false)]
    [InlineData("https://service.example?token=secret", false)]
    public void Validates_service_addresses(string url, bool expected) =>
        Assert.Equal(expected, ServiceEndpointOptions.IsValidUrl(url));
}
