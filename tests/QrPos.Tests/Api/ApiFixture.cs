using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Time.Testing;
using QrPos.Api;
using QrPos.Core;
using Testcontainers.PostgreSql;

namespace QrPos.Tests.Api;

[CollectionDefinition(Name)]
public sealed class ApiCollection : ICollectionFixture<ApiFixture>
{
    public const string Name = "api";
}

public sealed record TestTerminal(string Id, string Secret);

/// <summary>
/// The real API in memory against a throwaway PostgreSQL container with the real migrations.
/// The clock is fake and shared, so tests move time forward instead of waiting. Every test takes
/// its own terminal, which keeps tests independent although they share one database.
/// The image matches docker-compose.yml.
/// </summary>
public sealed class ApiFixture : IAsyncLifetime
{
    public const string Image = "postgres:18.6-alpine";
    public const string CashierPassword = "test-cashier-password";
    public const string JwtSigningKey = "test-jwt-signing-key-0123456789abcdef-0123456789";
    public const string TokenSecret = "test-token-secret-0123456789abcdef-0123456789";
    public const string PayUrlBase = "https://pay.test/p/";
    public const int LifetimeSeconds = 120;
    private const int TerminalCount = 64;

    private readonly PostgreSqlContainer _container = new PostgreSqlBuilder(Image).Build();
    private int _nextTerminal = -1;

    public FakeTimeProvider Clock { get; } = new(new DateTimeOffset(2026, 11, 13, 12, 0, 0, TimeSpan.Zero));

    public WebApplicationFactory<PaymentOptions> Factory { get; private set; } = null!;

    public const string WebhookUrl = "https://merchant.test/webhooks/payments";
    public const string WebhookSecret = "test-webhook-signing-secret";
    public const int WebhookMaxAttempts = 3;

    public RecordingReceiver Receiver { get; } = new(WebhookSecret);

    public PaymentRepository Repository => Factory.Services.GetRequiredService<PaymentRepository>();

    public WebhookDispatcher Dispatcher => Factory.Services.GetRequiredService<WebhookDispatcher>();

    public async ValueTask InitializeAsync()
    {
        await _container.StartAsync();
        Factory = new WebApplicationFactory<PaymentOptions>().WithWebHostBuilder(builder =>
        {
            // Program reads these before the services are built.
            builder.UseSetting("ConnectionStrings:Postgres", _container.GetConnectionString());
            builder.UseSetting("Payments:TokenSecret", TokenSecret);
            builder.UseSetting("Payments:PayUrlBase", PayUrlBase);
            builder.UseSetting("Payments:LifetimeSeconds", LifetimeSeconds.ToString(CultureInfo.InvariantCulture));
            builder.UseSetting("Payments:SweepIntervalSeconds", "0");   // tests run the sweep themselves
            builder.UseSetting("Cashier:Password", CashierPassword);
            builder.UseSetting("Cashier:JwtSigningKey", JwtSigningKey);
            // The test server has no client address, so all tests share one rate-limit bucket.
            // The customer-page limit is lifted; the sign-in limit keeps its default and has its own test.
            builder.UseSetting("RateLimits:PayPerMinute", "100000");
            // As on Azure. Requests without X-Forwarded-For are unaffected.
            builder.UseSetting("ForwardedHeaders:Enabled", "true");
            builder.UseSetting("Webhooks:Url", WebhookUrl);
            builder.UseSetting("Webhooks:SigningSecret", WebhookSecret);
            builder.UseSetting("Webhooks:PollSeconds", "0");            // tests run the dispatcher themselves
            builder.UseSetting("Webhooks:MaxAttempts", WebhookMaxAttempts.ToString(CultureInfo.InvariantCulture));
            builder.UseSetting("Webhooks:BatchSize", "10000");          // one call drains what other tests left behind
            for (var i = 0; i < TerminalCount; i++)
            {
                builder.UseSetting($"Terminals:{i}:Id", TerminalId(i));
                builder.UseSetting($"Terminals:{i}:Name", $"Test shop {i}");
                builder.UseSetting($"Terminals:{i}:Secret", TerminalSecret(i));
            }

            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<TimeProvider>();
                services.AddSingleton<TimeProvider>(Clock);
                // Webhooks go to an in-memory receiver instead of the network.
                services.AddHttpClient(WebhookDispatcher.HttpClientName)
                    .ConfigurePrimaryHttpMessageHandler(() => Receiver);
            });
        });
        _ = Factory.Server;   // start the host now, which also runs the migrations
    }

    public async ValueTask DisposeAsync()
    {
        if (Factory is not null)
        {
            await Factory.DisposeAsync();
        }

        await _container.DisposeAsync();
    }

    /// <summary>A terminal no other test uses.</summary>
    public TestTerminal NextTerminal()
    {
        var i = Interlocked.Increment(ref _nextTerminal);
        return i < TerminalCount
            ? new TestTerminal(TerminalId(i), TerminalSecret(i))
            : throw new InvalidOperationException("Raise TerminalCount: the tests need more terminals.");
    }

    /// <summary>A signed-in cashier. The token is made directly, so tests do not spend sign-in attempts.</summary>
    public HttpClient Cashier() => WithToken(CashierToken(Clock.GetUtcNow()));

    public HttpClient WithToken(string token)
    {
        var client = Factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    public static string CashierToken(DateTimeOffset issuedAt, string signingKey = JwtSigningKey) =>
        CashierAuth.CreateToken(new CashierOptions { JwtSigningKey = signingKey }, issuedAt, out _);

    public HttpClient Anonymous() => Factory.CreateClient();

    public static HttpRequestMessage CreateRequest(TestTerminal terminal, string amount, string key, string currency = "RSD") =>
        new(HttpMethod.Post, "/api/payments")
        {
            Headers = { { Endpoints.IdempotencyHeader, key } },
            Content = JsonContent.Create(new CreatePaymentRequest(terminal.Id, amount, currency)),
        };

    public async Task<PaymentResponse> CreateAsync(TestTerminal terminal, string amount = "450.00")
    {
        using var response = await Cashier().SendAsync(CreateRequest(terminal, amount, Guid.NewGuid().ToString()));
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<PaymentResponse>())!;
    }

    /// <summary>A terminal request signed the way the gateway signs it.</summary>
    public HttpRequestMessage Signed(
        TestTerminal terminal,
        HttpMethod method,
        string path,
        string? secret = null,
        DateTimeOffset? at = null,
        string? signedPath = null,
        byte[]? body = null,
        byte[]? signedBody = null)
    {
        var timestamp = (at ?? Clock.GetUtcNow()).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        var request = new HttpRequestMessage(method, path);
        request.Headers.Add(TerminalSignatureFilter.TerminalHeader, terminal.Id);
        request.Headers.Add(TerminalSignatureFilter.TimestampHeader, timestamp);
        request.Headers.Add(TerminalSignatureFilter.SignatureHeader,
            RequestSignature.Compute(secret ?? terminal.Secret, timestamp, method.Method, signedPath ?? path, signedBody ?? body ?? []));
        if (body is not null)
        {
            request.Content = new ByteArrayContent(body);
            request.Content.Headers.ContentType = new("application/json");
        }

        return request;
    }

    /// <summary>The gateway's call when the terminal's camera read a code, signed with the body.</summary>
    public HttpRequestMessage PayWithCode(TestTerminal terminal, Guid paymentId, string code) =>
        Signed(terminal, HttpMethod.Post, $"/api/terminal/payments/{paymentId}/pay-with-code",
            body: System.Text.Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { code })));

    public async Task<string> IssueCodeAsync()
    {
        using var response = await Anonymous().PostAsync("/api/customer/codes", null);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<CustomerCodeResponse>())!.Code;
    }

    public static string TokenOf(PaymentResponse payment) => payment.PayUrl[PayUrlBase.Length..];

    public static async Task<string?> ProblemCodeAsync(HttpResponseMessage response)
    {
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return document.RootElement.TryGetProperty("code", out var code) ? code.GetString() : null;
    }

    private static string TerminalId(int i) => $"test-term-{i:00}";

    private static string TerminalSecret(int i) => $"test-terminal-secret-{i:00}-0123456789abcdef";
}
