using HealthMonitoring.Api;
using HealthMonitoring.Domain;
using HealthMonitoring.Persistence;
using HealthMonitoring.Monitoring;
using HealthMonitoring.Reporting;
using HealthMonitoring.Components;
using HealthMonitoring.Health;
using HealthMonitoring.LogSearch;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using TransactionProcessing.CertificateDefaults;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddWindowsService(options =>
{
    options.ServiceName = "Transaction Processing - Health Monitoring";
});

builder.Configuration
    .AddJsonFile("appsettings.json", optional: true, reloadOnChange: true)
    .AddJsonFile($"appsettings.{builder.Environment.EnvironmentName}.json", optional: true, reloadOnChange: true)
    .AddEnvironmentVariables();

builder.WebHost.ConfigureTransactionProcessingHttps();

builder.Services.AddSingleton(new InitializationOptions
{
    RequireSqlServer = builder.Configuration.GetValue("Initialization:RequireSqlServer", true),
    RequireKurrentDb = builder.Configuration.GetValue("Initialization:RequireKurrentDb", true)
});
builder.Services.Configure<SqlServerMonitorOptions>(builder.Configuration.GetSection("Monitoring:SqlServer"));

builder.Services.AddDbContext<HealthMonitoringDbContext>(options =>
    options.UseSqlServer(builder.Configuration.GetConnectionString("HealthMonitoring")));
builder.Services.AddHealthMonitoringServices();
builder.Services.AddHttpClient();
builder.Services.AddHttpClient("CentralLogging")
    .RemoveAllLoggers()
    .ConfigureHttpClient(client => client.Timeout = TimeSpan.FromSeconds(20))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
builder.Services.AddScoped<ICentralLogSearchClient, CentralLogSearchClient>();
var authentication = builder.Services.AddAuthentication();
var identity = builder.Configuration.GetSection("CentralLogging:Identity");
bool logIdentityConfigured = Uri.TryCreate(identity["Authority"], UriKind.Absolute, out Uri? authority) &&
    authority.Scheme == Uri.UriSchemeHttps && !string.IsNullOrWhiteSpace(identity["ClientId"]) &&
    !string.IsNullOrWhiteSpace(identity["ClientSecret"]);
if (logIdentityConfigured)
{
    builder.Services.Configure<AuthenticationOptions>(options =>
    {
        options.DefaultAuthenticateScheme = CookieAuthenticationDefaults.AuthenticationScheme;
        options.DefaultSignInScheme = CookieAuthenticationDefaults.AuthenticationScheme;
        options.DefaultChallengeScheme = "LogSearchOidc";
    });
    authentication.AddCookie(CookieAuthenticationDefaults.AuthenticationScheme, options =>
    {
        options.Cookie.Name = "__Host-HealthMonitoring";
        options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
        options.Cookie.HttpOnly = true;
    }).AddOpenIdConnect("LogSearchOidc", options =>
    {
        options.Authority = identity["Authority"];
        options.ClientId = identity["ClientId"];
        options.ClientSecret = identity["ClientSecret"];
        options.SignInScheme = CookieAuthenticationDefaults.AuthenticationScheme;
        options.ResponseType = "code";
        options.UsePkce = true;
        options.MapInboundClaims = false;
        options.TokenValidationParameters = new TokenValidationParameters
        {
            NameClaimType = identity["NameClaimType"] ?? "name",
            RoleClaimType = identity["RoleClaimType"] ?? "roles"
        };
    });
}
builder.Services.AddAuthorization(options => options.AddPolicy(LogSearchAccess.Policy, policy =>
    policy.RequireAuthenticatedUser().RequireAssertion(context =>
        LogSearchAccess.HasRole(context.User, builder.Configuration["CentralLogging:RequiredRole"]))));
builder.Services.AddCascadingAuthenticationState();
builder.Services.AddRazorComponents().AddInteractiveServerComponents();
builder.Services.AddScoped<IDashboardQueryService, DashboardQueryService>();
builder.Services.AddScoped<IInitializationService, InitializationService>();
builder.Services.AddHealthChecks().AddCheck<SqlServerHealthCheck>("sql-server");

var app = builder.Build();

using (var scope = app.Services.CreateScope())
{
    var connectionString = app.Configuration.GetConnectionString("HealthMonitoring");
    if (!string.IsNullOrWhiteSpace(connectionString))
    {
        await scope.ServiceProvider
            .GetRequiredService<HealthMonitoringDbContext>()
            .Database
            .MigrateAsync();
    }
}

app.MapServiceRegistrationEndpoints(app.Environment.EnvironmentName);
app.MapDependencyMappingEndpoints();
app.MapInitializationEndpoints(app.Environment.EnvironmentName);
app.MapServerStatusEndpoints();
app.MapHealthChecks("/health");
app.UseStaticFiles();
app.UseAuthentication();
// A direct request without a hosting identity must fail closed even when no
// authentication challenge scheme has been configured.
app.Use(async (context, next) =>
{
    if (context.Request.Path.StartsWithSegments("/log-search") &&
        !LogSearchAccess.HasRole(context.User, app.Configuration["CentralLogging:RequiredRole"]))
    {
        if (context.User.Identity?.IsAuthenticated != true && logIdentityConfigured)
        {
            await context.ChallengeAsync("LogSearchOidc");
            return;
        }
        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        await context.Response.WriteAsync("Log search access denied.");
        return;
    }
    await next(context);
});
app.UseAuthorization();
app.UseAntiforgery();
app.MapRazorComponents<App>().AddInteractiveServerRenderMode();

app.Run();

public partial class Program
{
    protected Program()
    {
    }
}
