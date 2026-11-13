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
    .Validate(o => o.ApiKey.Length >= 32, "Cashier:ApiKey must be at least 32 characters.")
    .ValidateOnStart();

builder.Services.AddSingleton(TerminalRegistry.FromConfiguration(builder.Configuration));
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton(_ => NpgsqlDataSource.Create(connectionString));
builder.Services.AddSingleton<PaymentRepository>();
builder.Services.AddSingleton<PaymentService>();
builder.Services.AddHostedService<ExpirySweeper>();
builder.Services.AddProblemDetails();
builder.Services.AddHealthChecks().AddCheck<PostgresHealthCheck>("postgres", tags: ["ready"]);

var app = builder.Build();

if (app.Configuration.GetValue("Database:MigrateOnStartup", true))
{
    DatabaseMigrator.Migrate(connectionString, app.Logger);
}

// Live: the process answers. Ready: it can also reach the database.
app.MapHealthChecks("/health/live", new HealthCheckOptions { Predicate = _ => false });
app.MapHealthChecks("/health/ready", new HealthCheckOptions { Predicate = check => check.Tags.Contains("ready") });

app.MapCashierEndpoints();
app.MapTerminalEndpoints();
app.MapPayEndpoints();

app.Run();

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
