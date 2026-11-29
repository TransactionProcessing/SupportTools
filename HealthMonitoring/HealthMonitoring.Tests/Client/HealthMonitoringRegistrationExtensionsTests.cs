using HealthMonitoring.Client;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace HealthMonitoring.Tests.Client;

public sealed class HealthMonitoringRegistrationExtensionsTests
{
    [Fact]
    public void Registration_defaults_use_https_endpoints()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["HealthMonitoring:Service:ServiceId"] = "service"
            })
            .Build();
        var services = new ServiceCollection();

        services.AddHealthMonitoringRegistration(configuration);

        using var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<HealthMonitoringRegistrationConfiguration>();

        Assert.Equal(new Uri("https://localhost:9620/"), options.MonitoringServerUrl);
        Assert.Equal(new Uri("https://localhost/health"), options.Service.HealthUrl);
    }

    [Fact]
    public void Configuration_registration_binds_service_settings_and_adds_startup_registration()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["HealthMonitoring:MonitoringServerUrl"] = "https://monitoring.example/",
                ["HealthMonitoring:Service:ServiceId"] = "mobile-configuration",
                ["HealthMonitoring:Service:Name"] = "Mobile Configuration",
                ["HealthMonitoring:Service:HealthUrl"] = "https://mobile.example/healthui",
                ["HealthMonitoring:Service:Description"] = "Mobile Configuration",
                ["HealthMonitoring:Service:Version"] = "1.2.3",
                ["HealthMonitoring:Service:PollingInterval"] = "00:02:00",
                ["HealthMonitoring:Dependencies:0:DependencyName"] = "Security Service",
                ["HealthMonitoring:Dependencies:0:TargetServiceId"] = "security-service"
            })
            .Build();

        var services = new ServiceCollection();

        services.AddHealthMonitoringRegistration(configuration);

        using var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<HealthMonitoringRegistrationConfiguration>();

        Assert.Equal(new Uri("https://monitoring.example/"), options.MonitoringServerUrl);
        Assert.Equal("mobile-configuration", options.Service.ServiceId);
        Assert.Equal("1.2.3", options.Service.Version);
        Assert.Equal(TimeSpan.FromMinutes(2), options.Service.PollingInterval);
        Assert.Single(options.Dependencies);
        Assert.Contains(provider.GetServices<IHostedService>(), service => service is HealthMonitoringRegistrationHostedService);
    }

    [Fact]
    public void Missing_configuration_section_skips_automatic_registration()
    {
        var configuration = new ConfigurationBuilder().Build();
        var services = new ServiceCollection();

        services.AddHealthMonitoringRegistration(configuration);

        using var provider = services.BuildServiceProvider();

        Assert.Empty(provider.GetServices<IHostedService>());
        Assert.Throws<InvalidOperationException>(() =>
            provider.GetRequiredService<IHealthMonitoringRegistrationClient>());
    }

    [Fact]
    public async Task Startup_registration_calls_register_and_configure()
    {
        var configuration = new HealthMonitoringRegistrationConfiguration
        {
            Service = new ServiceRegistrationOptions
            {
                ServiceId = "mobile-configuration",
                Name = "Mobile Configuration",
                HealthUrl = new Uri("https://mobile.example/healthui")
            },
            Dependencies = [new DependencyMappingOptions("Security Service", "security-service")]
        };
        var client = new RecordingRegistrationClient();

        await new HealthMonitoringRegistrationHostedService(client, configuration)
            .StartAsync(CancellationToken.None);

        Assert.Same(configuration.Service, client.Service);
        Assert.Same(configuration.Dependencies, client.Dependencies);
    }

    private sealed class RecordingRegistrationClient : IHealthMonitoringRegistrationClient
    {
        public ServiceRegistrationOptions? Service { get; private set; }
        public IEnumerable<DependencyMappingOptions>? Dependencies { get; private set; }

        public Task<ServiceRegistrationResult?> RegisterAsync(ServiceRegistrationOptions options, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new NotSupportedException($"RegisterAsync is not used for {options.ServiceId}.");
        }

        public Task SetDependencyMappingsAsync(string serviceId, IEnumerable<DependencyMappingOptions> mappings, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new NotSupportedException($"SetDependencyMappingsAsync is not used for {serviceId} with {mappings.Count()} mappings.");
        }

        public Task<ServiceRegistrationResult?> RegisterAndConfigureAsync(ServiceRegistrationOptions options, IEnumerable<DependencyMappingOptions> mappings, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Service = options;
            Dependencies = mappings;
            return Task.FromResult<ServiceRegistrationResult?>(new ServiceRegistrationResult(options.ServiceId, "created", Guid.NewGuid()));
        }
    }
}
