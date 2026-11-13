using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Options;
using QrPos.Core;

namespace QrPos.Api;

/// <summary>Cashier endpoints: one shared key in X-Api-Key.</summary>
public sealed class CashierKeyFilter(IOptions<CashierOptions> options) : IEndpointFilter
{
    public const string HeaderName = "X-Api-Key";

    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var presented = context.HttpContext.Request.Headers[HeaderName].ToString();
        // Hash both sides first so the comparison is constant-time even when the lengths differ.
        var matches = CryptographicOperations.FixedTimeEquals(
            SHA256.HashData(Encoding.UTF8.GetBytes(presented)),
            SHA256.HashData(Encoding.UTF8.GetBytes(options.Value.ApiKey)));

        return matches
            ? await next(context)
            : Responses.Problem(StatusCodes.Status401Unauthorized, "invalid_api_key", "Missing or wrong API key.");
    }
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

        using var body = new MemoryStream();
        if (request.ContentLength is null or <= MaxBodyBytes)
        {
            await request.Body.CopyToAsync(body, context.HttpContext.RequestAborted);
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
