using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using CentralLogging.Api.Hosting;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace CentralLogging.Tests;

public sealed class CentralLoggingListenerTests
{
    [Fact]
    public async Task Listener_accepts_https_on_all_interfaces()
    {
        using RSA key = RSA.Create(2048);
        CertificateRequest request = new("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        SubjectAlternativeNameBuilder names = new();
        names.AddDnsName("localhost");
        request.CertificateExtensions.Add(names.Build());
        using X509Certificate2 generated = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1));
        using X509Certificate2 certificate = X509CertificateLoader.LoadPkcs12(generated.Export(X509ContentType.Pkcs12), null);

        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.WebHost.UseKestrel().ConfigureKestrel(options =>
        {
            options.ConfigureHttpsDefaults(https => https.ServerCertificate = certificate);
            CentralLoggingListener.Configure(options, 0);
        });
        await using WebApplication app = builder.Build();
        app.MapGet("/health", () => "ready");
        await app.StartAsync();

        String address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        Uri bound = new(address);
        bound.Scheme.ShouldBe("https");
        (bound.Host is "[::]" or "0.0.0.0").ShouldBeTrue();
        using HttpClientHandler handler = new()
        {
            ServerCertificateCustomValidationCallback = (_, presented, _, _) => presented?.Thumbprint == certificate.Thumbprint
        };
        using HttpClient client = new(handler);
        (await client.GetStringAsync($"https://localhost:{bound.Port}/health")).ShouldBe("ready");
    }
}
