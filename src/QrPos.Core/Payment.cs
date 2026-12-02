namespace QrPos.Core;

/// <summary>
/// A payment starts as Pending and ends in exactly one of the other three states.
/// There is no way back: a paid, expired or cancelled payment never changes again.
/// </summary>
public enum PaymentStatus
{
    Pending,
    Paid,
    Expired,
    Cancelled,
}

public sealed record Payment(
    Guid Id,
    string TerminalId,
    long AmountMinor,
    string Currency,
    PaymentStatus Status,
    string Reference,
    DateTimeOffset CreatedAt,
    DateTimeOffset ExpiresAt,
    DateTimeOffset? CompletedAt,
    string? CancelledBy,
    string? PaidWith = null)
{
    /// <summary>
    /// The status as of <paramref name="now"/>. A pending payment past its deadline is expired
    /// even if the background sweep has not written that to the database yet.
    /// </summary>
    public PaymentStatus StatusAt(DateTimeOffset now) =>
        Status == PaymentStatus.Pending && ExpiresAt <= now ? PaymentStatus.Expired : Status;

    public DateTimeOffset? CompletedAtAt(DateTimeOffset now) =>
        Status == PaymentStatus.Pending && ExpiresAt <= now ? ExpiresAt : CompletedAt;

    public int SecondsLeftAt(DateTimeOffset now) =>
        StatusAt(now) == PaymentStatus.Pending ? (int)Math.Ceiling((ExpiresAt - now).TotalSeconds) : 0;
}
