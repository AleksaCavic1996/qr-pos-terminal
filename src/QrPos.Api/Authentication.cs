using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using QrPos.Core;

namespace QrPos.Api;

/// <summary>
/// The cashier signs in with a password and gets a short-lived JWT, which the cashier page keeps in
/// memory for the browser session. A long-lived API key cannot be used here: anything shipped to a
/// browser is public.
/// </summary>
public static class CashierAuth
{
    private const string Issuer = "qrpos-api";
    private const string Audience = "qrpos-cashier";

    public static void AddCashierAuthentication(this IServiceCollection services)
    {
        services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer();
        services.AddOptions<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme)
            .Configure<IOptions<CashierOptions>, TimeProvider>((jwt, cashier, clock) =>
            {
                jwt.MapInboundClaims = false;
                jwt.TokenValidationParameters = new TokenValidationParameters
                {
                    ValidIssuer = Issuer,
                    ValidAudience = Audience,
                    IssuerSigningKey = SigningKey(cashier.Value),
                    ValidAlgorithms = [SecurityAlgorithms.HmacSha256],
                    // Expiry is checked against the application clock, like everything else here,
                    // so tests can move time instead of waiting.
                    LifetimeValidator = (notBefore, expires, _, _) =>
                    {
                        var now = clock.GetUtcNow().UtcDateTime;
                        return expires is not null && now < expires && (notBefore is null || now >= notBefore);
                    },
                };
            });
        services.AddAuthorization();
    }

    public static bool PasswordMatches(CashierOptions options, string? presented) =>
        // Hash both sides first so the comparison is constant-time even when the lengths differ.
        CryptographicOperations.FixedTimeEquals(
            SHA256.HashData(Encoding.UTF8.GetBytes(presented ?? "")),
            SHA256.HashData(Encoding.UTF8.GetBytes(options.Password)));

    public static string CreateToken(CashierOptions options, DateTimeOffset now, out DateTimeOffset expiresAt)
    {
        expiresAt = now.AddMinutes(options.TokenLifetimeMinutes);
        return new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = Issuer,
            Audience = Audience,
            Subject = new ClaimsIdentity([new Claim(JwtRegisteredClaimNames.Sub, "cashier")]),
            IssuedAt = now.UtcDateTime,
            NotBefore = now.UtcDateTime,
            Expires = expiresAt.UtcDateTime,
            SigningCredentials = new SigningCredentials(SigningKey(options), SecurityAlgorithms.HmacSha256),
        });
    }

    private static SymmetricSecurityKey SigningKey(CashierOptions options) =>
        new(Encoding.UTF8.GetBytes(options.JwtSigningKey));
}

/// <summary>
/// Terminal endpoints: every request is signed with the terminal's own secret
/// (see <see cref="RequestSignature"/>). An unknown terminal and a bad signature get the same answer.
/// </summary>
public sealed class TerminalSignatureFilter(TerminalRegistry terminals, TimeProvider clock) : IEndpointFilter
{
    public const string TerminalHeader = "X-Terminal-Id";
    public const string TimestampHeader = "X-Timestamp";
    public const string SignatureHeader = "X-Signature";

    private const string ItemKey = "terminal";
    private const int MaxBodyBytes = 16 * 1024;
    private static readonly TimeSpan Tolerance = TimeSpan.FromMinutes(5);

    public static TerminalOptions Terminal(HttpContext context) => (TerminalOptions)context.Items[ItemKey]!;

    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var request = context.HttpContext.Request;
        var terminal = terminals.Find(request.Headers[TerminalHeader].ToString());

        // Buffered and rewound, so the endpoint can read the body again after the check.
        request.EnableBuffering(MaxBodyBytes);
        using var body = new MemoryStream();
        if (request.ContentLength is null or <= MaxBodyBytes)
        {
            await request.Body.CopyToAsync(body, context.HttpContext.RequestAborted);
            request.Body.Position = 0;
        }

        var valid = terminal is not null && RequestSignature.IsValid(
            terminal.Secret,
            request.Headers[TimestampHeader].ToString(),
            request.Headers[SignatureHeader].ToString(),
            request.Method,
            request.Path + request.QueryString,
            body.GetBuffer().AsSpan(0, (int)body.Length),
            clock.GetUtcNow(),
            Tolerance);

        if (!valid)
        {
            return Responses.Problem(StatusCodes.Status401Unauthorized, "invalid_signature", "Missing or wrong request signature.");
        }

        context.HttpContext.Items[ItemKey] = terminal;
        return await next(context);
    }
}
