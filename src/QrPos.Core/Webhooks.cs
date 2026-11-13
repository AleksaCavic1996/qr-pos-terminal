using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace QrPos.Core;

/// <summary>
/// The event types the receiver (the azure-webhook-processor project) understands, and how this
/// system's payment lifecycle maps onto them:
///   created            -> payment.authorized
///   paid               -> payment.captured
///   expired, cancelled -> payment.failed
/// </summary>
public static class PaymentEvents
{
    public const string Authorized = "payment.authorized";
    public const string Captured = "payment.captured";
    public const string Failed = "payment.failed";
}

/// <summary>The webhook body. Property names and types follow the receiver's PaymentEvent contract.</summary>
public sealed record PaymentEventBody(
    string EventId,
    string Type,
    string PaymentId,
    long Amount,
    string Currency,
    DateTimeOffset OccurredAt)
{
    public byte[] ToJson() => JsonSerializer.SerializeToUtf8Bytes(this, JsonSerializerOptions.Web);
}

/// <summary>
/// The receiver's signature scheme: HMAC-SHA256 over "{timestamp}.{rawBody}", sent as "sha256=hex".
/// Signing the timestamp stops an old captured request from being replayed with a fresh timestamp.
/// </summary>
public static class WebhookSignature
{
    public const string TimestampHeader = "X-Webhook-Timestamp";
    public const string SignatureHeader = "X-Webhook-Signature";

    public static string Compute(string secret, string timestamp, ReadOnlySpan<byte> body)
    {
        using var hmac = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, Encoding.UTF8.GetBytes(secret));
        hmac.AppendData(Encoding.UTF8.GetBytes(timestamp + "."));
        hmac.AppendData(body);
        return "sha256=" + Convert.ToHexStringLower(hmac.GetHashAndReset());
    }
}
