namespace QrPos.Api;

public sealed class PaymentOptions
{
    /// <summary>Secret for the MAC inside the QR token.</summary>
    public string TokenSecret { get; set; } = "";

    /// <summary>The customer page address the token is appended to, for example "https://pay.example/p/".</summary>
    public string PayUrlBase { get; set; } = "";

    /// <summary>How long a customer has to pay before the payment expires.</summary>
    public int LifetimeSeconds { get; set; } = 120;

    /// <summary>How long a customer's own code (shown to the terminal's camera) can be used.</summary>
    public int CustomerCodeSeconds { get; set; } = 60;

    /// <summary>How often overdue payments are marked expired. Zero turns the background sweep off.</summary>
    public int SweepIntervalSeconds { get; set; } = 5;

    public long MaxAmountMinor { get; set; } = 100_000_000;

    public string[] Currencies { get; set; } = ["RSD"];
}

public sealed class CashierOptions
{
    /// <summary>What the cashier types on the sign-in screen.</summary>
    public string Password { get; set; } = "";

    /// <summary>Key the API signs and checks cashier tokens with.</summary>
    public string JwtSigningKey { get; set; } = "";

    /// <summary>One working day by default; the cashier signs in again after that.</summary>
    public int TokenLifetimeMinutes { get; set; } = 480;
}

/// <summary>Requests per minute per client address on the endpoints that need no sign-in.</summary>
public sealed class RateLimitOptions
{
    /// <summary>Sign-in attempts. Low, because the only thing to guess is one password.</summary>
    public int LoginPerMinute { get; set; } = 5;

    /// <summary>The customer's page (it polls while the payment is pending).</summary>
    public int PayPerMinute { get; set; } = 120;
}

public sealed class TerminalOptions
{
    public string Id { get; set; } = "";

    /// <summary>Shown to the customer on the payment page.</summary>
    public string Name { get; set; } = "";

    /// <summary>The terminal's own HMAC secret.</summary>
    public string Secret { get; set; } = "";
}

/// <summary>
/// The terminals this API knows, from configuration (in Azure the secrets come from Key Vault).
/// HMAC needs the secret itself on the server, so there is no way to keep only a hash of it.
/// </summary>
public sealed class TerminalRegistry
{
    private readonly Dictionary<string, TerminalOptions> _terminals;

    public TerminalRegistry(IEnumerable<TerminalOptions> terminals)
    {
        _terminals = terminals.ToDictionary(t => t.Id, StringComparer.Ordinal);
    }

    public static TerminalRegistry FromConfiguration(IConfiguration configuration)
    {
        var terminals = configuration.GetSection("Terminals").Get<List<TerminalOptions>>() ?? [];
        foreach (var terminal in terminals)
        {
            if (string.IsNullOrWhiteSpace(terminal.Id) || terminal.Secret.Length < 32)
            {
                throw new InvalidOperationException(
                    $"Terminal '{terminal.Id}' needs an id and a secret of at least 32 characters.");
            }
        }

        return new TerminalRegistry(terminals);
    }

    public IEnumerable<TerminalOptions> All => _terminals.Values.OrderBy(t => t.Id, StringComparer.Ordinal);

    public TerminalOptions? Find(string? id) =>
        id is not null && _terminals.TryGetValue(id, out var terminal) ? terminal : null;
}
