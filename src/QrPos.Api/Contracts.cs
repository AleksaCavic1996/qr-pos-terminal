using QrPos.Core;

namespace QrPos.Api;

public sealed record CreatePaymentRequest(string? TerminalId, string? Amount, string? Currency);

public sealed record LoginRequest(string? Password);

public sealed record LoginResponse(string Token, DateTimeOffset ExpiresAt);

public sealed record TerminalResponse(string Id, string Name);

/// <summary>What the cashier and the terminal see. Amounts are decimal strings, never floating point numbers.</summary>
public sealed record PaymentResponse(
    Guid Id,
    string TerminalId,
    string Amount,
    string Currency,
    string Status,
    string Reference,
    DateTimeOffset CreatedAt,
    DateTimeOffset ExpiresAt,
    DateTimeOffset? CompletedAt,
    int SecondsLeft,
    string PayUrl,
    string? PaidWith);

/// <summary>What the customer's page sees: enough to check the amount and the reference, no internal ids.</summary>
public sealed record PayPageResponse(
    string Merchant,
    string Amount,
    string Currency,
    string Reference,
    string Status,
    DateTimeOffset ExpiresAt,
    int SecondsLeft);

/// <summary>A customer's one-time code, shown as a QR code on the phone.</summary>
public sealed record CustomerCodeResponse(string Code, DateTimeOffset ExpiresAt, int SecondsLeft);

/// <summary>What the customer's phone learns about its code: "Unused", "Used" (with the payment) or "Expired".</summary>
public sealed record CustomerCodeStatusResponse(
    string Status,
    string? Merchant,
    string? Amount,
    string? Currency,
    string? Reference);

/// <summary>Sent by the gateway when the terminal's camera read a customer's code.</summary>
public sealed record PayWithCodeRequest(string? Code);

public sealed record TerminalStateResponse(DateTimeOffset ServerTime, PaymentResponse? Payment);

public static class Responses
{
    public static PaymentResponse ToResponse(this Payment payment, PaymentService service)
    {
        var now = service.Now;
        return new PaymentResponse(
            payment.Id,
            payment.TerminalId,
            Money.Format(payment.AmountMinor),
            payment.Currency,
            payment.StatusAt(now).ToString(),
            payment.Reference,
            payment.CreatedAt,
            payment.ExpiresAt,
            payment.CompletedAtAt(now),
            payment.SecondsLeftAt(now),
            service.PayUrl(payment),
            payment.PaidWith);
    }

    /// <summary>An RFC 9457 problem with a stable machine-readable code next to the human-readable text.</summary>
    public static IResult Problem(int statusCode, string code, string detail) =>
        Results.Problem(
            detail: detail,
            statusCode: statusCode,
            extensions: new Dictionary<string, object?> { ["code"] = code });

    /// <summary>Why a payment that is no longer pending cannot be paid or cancelled.</summary>
    public static IResult NotPending(Payment payment, DateTimeOffset now) => payment.StatusAt(now) switch
    {
        PaymentStatus.Paid => Problem(StatusCodes.Status409Conflict, "already_paid", "The payment has already been paid."),
        PaymentStatus.Expired => Problem(StatusCodes.Status409Conflict, "expired", "The payment has expired."),
        PaymentStatus.Cancelled => Problem(StatusCodes.Status409Conflict, "cancelled", "The payment was cancelled."),
        _ => Problem(StatusCodes.Status409Conflict, "not_pending", "The payment cannot be changed."),
    };
}
