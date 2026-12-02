using Microsoft.Extensions.Options;
using QrPos.Core;

namespace QrPos.Api;

public static class Endpoints
{
    public const string IdempotencyHeader = "Idempotency-Key";

    public const string LoginRateLimit = "login";
    public const string PayRateLimit = "pay";

    /// <summary>The cashier signs in, then creates, reads and cancels payments.</summary>
    public static void MapCashierEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/api/auth/login", (LoginRequest request, IOptions<CashierOptions> options, TimeProvider clock) =>
            CashierAuth.PasswordMatches(options.Value, request.Password)
                ? Results.Ok(new LoginResponse(
                    CashierAuth.CreateToken(options.Value, clock.GetUtcNow(), out var expiresAt), expiresAt))
                : Responses.Problem(StatusCodes.Status401Unauthorized, "invalid_credentials", "Wrong password."))
            .RequireRateLimiting(LoginRateLimit);

        app.MapGet("/api/terminals", (TerminalRegistry terminals) =>
                Results.Ok(terminals.All.Select(t => new TerminalResponse(t.Id, t.Name))))
            .RequireAuthorization();

        var group = app.MapGroup("/api/payments").RequireAuthorization();

        group.MapGet("", async (string? terminalId, int? limit, PaymentService service, CancellationToken cancellationToken) =>
            Results.Ok((await service.ListRecentAsync(terminalId, limit ?? 20, cancellationToken))
                .Select(payment => payment.ToResponse(service))));

        group.MapPost("", async (
            CreatePaymentRequest request,
            HttpContext http,
            PaymentService service,
            TerminalRegistry terminals,
            IOptions<PaymentOptions> options,
            CancellationToken cancellationToken) =>
        {
            var key = http.Request.Headers[IdempotencyHeader].ToString();
            if (key.Length is 0 or > 100)
            {
                return Responses.Problem(StatusCodes.Status400BadRequest, "idempotency_key_required",
                    $"Send an {IdempotencyHeader} header of at most 100 characters.");
            }

            if (!Money.TryParseMinor(request.Amount, out var amountMinor)
                || amountMinor <= 0
                || amountMinor > options.Value.MaxAmountMinor)
            {
                return Responses.Problem(StatusCodes.Status400BadRequest, "invalid_amount",
                    "The amount must be a positive decimal string with at most two decimals, for example \"450.00\".");
            }

            if (request.Currency is null || !options.Value.Currencies.Contains(request.Currency))
            {
                return Responses.Problem(StatusCodes.Status400BadRequest, "invalid_currency", "Unsupported currency.");
            }

            if (terminals.Find(request.TerminalId) is not { } terminal)
            {
                return Responses.Problem(StatusCodes.Status404NotFound, "unknown_terminal", "No such terminal.");
            }

            var result = await service.CreateAsync(terminal.Id, amountMinor, request.Currency, key, cancellationToken);
            return result.Outcome switch
            {
                CreateOutcome.Created => Results.Created(
                    $"/api/payments/{result.Payment!.Id}", result.Payment.ToResponse(service)),
                CreateOutcome.Replayed => Results.Ok(result.Payment!.ToResponse(service)),
                CreateOutcome.KeyReused => Responses.Problem(StatusCodes.Status422UnprocessableEntity,
                    "idempotency_key_reused", "This idempotency key was already used for a different request."),
                _ => Responses.Problem(StatusCodes.Status409Conflict, "terminal_busy",
                    "The terminal is still showing another payment."),
            };
        });

        group.MapGet("{id:guid}", async (Guid id, PaymentService service, CancellationToken cancellationToken) =>
            await service.GetAsync(id, cancellationToken) is { } payment
                ? Results.Ok(payment.ToResponse(service))
                : Responses.Problem(StatusCodes.Status404NotFound, "not_found", "No such payment."));

        group.MapPost("{id:guid}/cancel", (Guid id, PaymentService service, CancellationToken cancellationToken) =>
            CancelAsync(service, id, "cashier", terminalId: null, cancellationToken));
    }

    /// <summary>The gateway asks what its terminal should show and reports the cancel button.</summary>
    public static void MapTerminalEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/terminal").AddEndpointFilter<TerminalSignatureFilter>();

        group.MapGet("state", async (HttpContext http, PaymentService service, CancellationToken cancellationToken) =>
        {
            var terminal = TerminalSignatureFilter.Terminal(http);
            var latest = await service.GetLatestForTerminalAsync(terminal.Id, cancellationToken);
            return Results.Ok(new TerminalStateResponse(service.Now, latest?.ToResponse(service)));
        });

        group.MapPost("payments/{id:guid}/cancel", (
            Guid id, HttpContext http, PaymentService service, CancellationToken cancellationToken) =>
            CancelAsync(service, id, "terminal", TerminalSignatureFilter.Terminal(http).Id, cancellationToken));

        // The terminal's camera read a customer's code while this payment was on the screen.
        // The body is read here and not bound as a parameter: binding would run before the
        // signature filter and leave it nothing to check.
        group.MapPost("payments/{id:guid}/pay-with-code", async (
            Guid id, HttpContext http, PaymentService service, CancellationToken cancellationToken) =>
        {
            PayWithCodeRequest? request;
            try
            {
                request = await http.Request.ReadFromJsonAsync<PayWithCodeRequest>(cancellationToken);
            }
            catch (Exception ex) when (ex is System.Text.Json.JsonException or InvalidOperationException)
            {
                request = null;
            }

            var result = await service.PayWithCodeAsync(id, TerminalSignatureFilter.Terminal(http).Id, request?.Code, cancellationToken);
            return result.Outcome switch
            {
                CodeOutcome.Paid => Results.Ok(result.Payment!.ToResponse(service)),
                CodeOutcome.Invalid => Responses.Problem(StatusCodes.Status400BadRequest, "invalid_code", "Not a valid customer code."),
                CodeOutcome.Expired => Responses.Problem(StatusCodes.Status410Gone, "code_expired", "The customer code has expired."),
                CodeOutcome.Used => Responses.Problem(StatusCodes.Status409Conflict, "code_used", "The customer code was already used."),
                CodeOutcome.NotFound => Responses.Problem(StatusCodes.Status404NotFound, "not_found", "No such payment."),
                _ => Responses.NotPending(result.Payment!, service.Now),
            };
        });
    }

    /// <summary>
    /// The customer's own code, for the terminal's camera. No login: in this simulation the code
    /// stands for the customer's wallet. Limited per address like the customer's payment page.
    /// </summary>
    public static void MapCustomerEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/customer/codes").RequireRateLimiting(PayRateLimit);

        group.MapPost("", (PaymentService service) =>
        {
            var issued = service.IssueCustomerCode();
            return Results.Ok(new CustomerCodeResponse(
                issued.Code, issued.ExpiresAt, (int)Math.Ceiling((issued.ExpiresAt - service.Now).TotalSeconds)));
        });

        // The phone asks whether its code was used, to show the customer what they paid for.
        group.MapGet("{code}", async (
            string code, PaymentService service, TerminalRegistry terminals, CancellationToken cancellationToken) =>
        {
            if (await service.GetCodeStatusAsync(code, cancellationToken) is not { } status)
            {
                return Responses.Problem(StatusCodes.Status404NotFound, "unknown_code", "This code is not valid.");
            }

            var payment = status.Payment;
            return Results.Ok(new CustomerCodeStatusResponse(
                status.Status,
                payment is null ? null : terminals.Find(payment.TerminalId)?.Name ?? payment.TerminalId,
                payment is null ? null : Money.Format(payment.AmountMinor),
                payment?.Currency,
                payment?.Reference));
        });
    }

    /// <summary>The customer's page: opened from the QR code, no login. The signed token is the only credential.</summary>
    public static void MapPayEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/pay").RequireRateLimiting(PayRateLimit);

        group.MapGet("{token}", async (
            string token, PaymentService service, TerminalRegistry terminals, CancellationToken cancellationToken) =>
        {
            if (!service.TryReadToken(token, out var id) || await service.GetAsync(id, cancellationToken) is not { } payment)
            {
                return UnknownLink();
            }

            var now = service.Now;
            return Results.Ok(new PayPageResponse(
                terminals.Find(payment.TerminalId)?.Name ?? payment.TerminalId,
                Money.Format(payment.AmountMinor),
                payment.Currency,
                payment.Reference,
                payment.StatusAt(now).ToString(),
                payment.ExpiresAt,
                payment.SecondsLeftAt(now)));
        });

        group.MapPost("{token}/confirm", async (string token, PaymentService service, CancellationToken cancellationToken) =>
        {
            if (!service.TryReadToken(token, out var id))
            {
                return UnknownLink();
            }

            var result = await service.ConfirmAsync(id, cancellationToken);
            return result.Outcome switch
            {
                TransitionOutcome.Done => Results.Ok(new { status = PaymentStatus.Paid.ToString() }),
                TransitionOutcome.NotFound => UnknownLink(),
                _ => Responses.NotPending(result.Payment!, service.Now),
            };
        });
    }

    private static async Task<IResult> CancelAsync(
        PaymentService service, Guid id, string cancelledBy, string? terminalId, CancellationToken cancellationToken)
    {
        var result = await service.CancelAsync(id, cancelledBy, terminalId, cancellationToken);
        return result.Outcome switch
        {
            TransitionOutcome.Done => Results.Ok(result.Payment!.ToResponse(service)),
            TransitionOutcome.NotFound => Responses.Problem(StatusCodes.Status404NotFound, "not_found", "No such payment."),
            // Cancelling twice is not an error: a retried request must get the same answer as the first one.
            _ when result.Payment!.Status == PaymentStatus.Cancelled => Results.Ok(result.Payment.ToResponse(service)),
            _ => Responses.NotPending(result.Payment!, service.Now),
        };
    }

    /// <summary>A forged token and a token for a missing payment look the same from outside.</summary>
    private static IResult UnknownLink() =>
        Responses.Problem(StatusCodes.Status404NotFound, "unknown_link", "This payment link is not valid.");
}
