using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Npgsql;
using QrPos.Api;

var builder = WebApplication.CreateBuilder(args);

var connectionString = builder.Configuration.GetConnectionString("Postgres")
    ?? throw new InvalidOperationException("ConnectionStrings:Postgres is not configured.");

// Fail at startup, not at the first request, when a secret is missing or too short to be one.
builder.Services.AddOptions<PaymentOptions>()
    .Bind(builder.Configuration.GetSection("Payments"))
    .Validate(o => o.TokenSecret.Length >= 32, "Payments:TokenSecret must be at least 32 characters.")
    .Validate(o => Uri.TryCreate(o.PayUrlBase, UriKind.Absolute, out _), "Payments:PayUrlBase must be an absolute URL.")
    .Validate(o => o.LifetimeSeconds is > 0 and <= 3600, "Payments:LifetimeSeconds must be between 1 and 3600.")
    .ValidateOnStart();
builder.Services.AddOptions<CashierOptions>()
    .Bind(builder.Configuration.GetSection("Cashier"))
    .Validate(o => o.Password.Length >= 12, "Cashier:Password must be at least 12 characters.")
    .Validate(o => o.JwtSigningKey.Length >= 32, "Cashier:JwtSigningKey must be at least 32 characters.")
    .ValidateOnStart();

builder.Services.AddSingleton(TerminalRegistry.FromConfiguration(builder.Configuration));
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton(_ => NpgsqlDataSource.Create(connectionString));
builder.Services.AddSingleton<PaymentRepository>();
builder.Services.AddSingleton<PaymentService>();
builder.Services.AddHostedService<ExpirySweeper>();

builder.Services.AddOptions<WebhookOptions>()
    .Bind(builder.Configuration.GetSection("Webhooks"))
    .Validate(o => o.Url.Length == 0 || Uri.TryCreate(o.Url, UriKind.Absolute, out _), "Webhooks:Url must be an absolute URL.")
    .Validate(o => o.Url.Length == 0 || o.SigningSecret.Length >= 16, "Webhooks:SigningSecret must be set when Webhooks:Url is.")
    .ValidateOnStart();
builder.Services.AddHttpClient(WebhookDispatcher.HttpClientName, client => client.Timeout = TimeSpan.FromSeconds(10));
builder.Services.AddSingleton<WebhookDispatcher>();
builder.Services.AddHostedService(services => services.GetRequiredService<WebhookDispatcher>());
builder.Services.AddProblemDetails();
builder.Services.AddHealthChecks().AddCheck<PostgresHealthCheck>("postgres", tags: ["ready"]);
builder.Services.AddCashierAuthentication();

// The pages are served from another origin (the Vite dev server locally, Static Web Apps on Azure).
var allowedOrigins = builder.Configuration.GetSection("Cors:Origins").Get<string[]>() ?? [];
builder.Services.AddCors(cors => cors.AddDefaultPolicy(policy => policy
    .WithOrigins(allowedOrigins)
    .WithMethods("GET", "POST")
    .WithHeaders("Authorization", "Content-Type", Endpoints.IdempotencyHeader)));

// Sign-in and the customer's page need no credentials, so they are limited per client address.
var limits = builder.Configuration.GetSection("RateLimits").Get<RateLimitOptions>() ?? new RateLimitOptions();
builder.Services.AddRateLimiter(limiter =>
{
    limiter.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    limiter.AddPolicy(Endpoints.LoginRateLimit, http => PerClient(http, limits.LoginPerMinute));
    limiter.AddPolicy(Endpoints.PayRateLimit, http => PerClient(http, limits.PayPerMinute));
});

var app = builder.Build();

if (app.Configuration.GetValue("Database:MigrateOnStartup", true))
{
    DatabaseMigrator.Migrate(connectionString, app.Logger);
}

app.UseCors();
app.UseRateLimiter();
app.UseAuthentication();
app.UseAuthorization();

// Live: the process answers. Ready: it can also reach the database.
app.MapHealthChecks("/health/live", new HealthCheckOptions { Predicate = _ => false });
app.MapHealthChecks("/health/ready", new HealthCheckOptions { Predicate = check => check.Tags.Contains("ready") });

app.MapCashierEndpoints();
app.MapTerminalEndpoints();
app.MapPayEndpoints();

app.Run();

static RateLimitPartition<string> PerClient(HttpContext http, int permitsPerMinute) =>
    RateLimitPartition.GetFixedWindowLimiter(
        http.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = permitsPerMinute, Window = TimeSpan.FromMinutes(1) });

namespace QrPos.Api
{
    public sealed class PostgresHealthCheck(NpgsqlDataSource dataSource) : IHealthCheck
    {
        public async Task<HealthCheckResult> CheckHealthAsync(
            HealthCheckContext context, CancellationToken cancellationToken = default)
        {
            try
            {
                await using var command = dataSource.CreateCommand("SELECT 1");
                await command.ExecuteScalarAsync(cancellationToken);
                return HealthCheckResult.Healthy();
            }
            catch (Exception ex)
            {
                return HealthCheckResult.Unhealthy("PostgreSQL is not reachable.", ex);
            }
        }
    }
}
