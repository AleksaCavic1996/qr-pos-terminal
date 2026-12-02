using System.Buffers;
using System.Buffers.Binary;
using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;

namespace QrPos.Core;

/// <summary>
/// The value inside the QR code: which payment, until when, and a MAC that proves the server issued it.
///
/// Layout (37 bytes, base64url, 50 characters):
///   [0]      version (1)
///   [1..17)  payment id
///   [17..21) expiry, unix seconds, big endian
///   [21..37) first 16 bytes of HMAC-SHA256 over bytes [0..21)
///
/// It is binary and the MAC is truncated to 128 bits on purpose: every extra character makes the
/// QR code denser, and the terminal's screen is 240 pixels high. The token is not a secret and is
/// not what prevents double payment; the database does that. It only stops anyone from making up
/// a valid payment link or probing payment ids.
/// </summary>
public static class PaymentToken
{
    private const byte Version = 1;

    public static string Create(Guid paymentId, DateTimeOffset expiresAt, string secret) =>
        SignedId.Create(Version, paymentId, expiresAt, secret);

    public static bool TryParse(string? token, string secret, out Guid paymentId, out DateTimeOffset expiresAt) =>
        SignedId.TryParse(Version, token, secret, out paymentId, out expiresAt);
}

/// <summary>
/// The code a customer shows to the terminal's camera instead of scanning the terminal's QR code
/// ("customer-presented" mode). Same layout as <see cref="PaymentToken"/>, but its own version
/// byte, which the MAC covers: a payment link can never pass as a customer code or the other way round.
///
/// The text in the QR code is <see cref="QrPrefix"/> followed by the token, so the terminal can
/// ignore every other QR code its camera happens to see. The code is short-lived and single-use;
/// the database records each use, so the MAC only has to prove that the server issued it.
/// </summary>
public static class CustomerCode
{
    public const string QrPrefix = "QRPOS-C:";

    private const byte Version = 0x43;   // 'C'

    public static string Create(Guid codeId, DateTimeOffset expiresAt, string secret) =>
        QrPrefix + SignedId.Create(Version, codeId, expiresAt, secret);

    /// <summary>Accepts the text from the QR code, with or without the prefix.</summary>
    public static bool TryParse(string? code, string secret, out Guid codeId, out DateTimeOffset expiresAt)
    {
        var token = code is not null && code.StartsWith(QrPrefix, StringComparison.Ordinal) ? code[QrPrefix.Length..] : code;
        return SignedId.TryParse(Version, token, secret, out codeId, out expiresAt);
    }
}

/// <summary>An id and an expiry with a truncated HMAC; see <see cref="PaymentToken"/> for the layout.</summary>
internal static class SignedId
{
    private const int SignedLength = 21;
    private const int MacLength = 16;
    private const int TotalLength = SignedLength + MacLength;

    public static string Create(byte version, Guid id, DateTimeOffset expiresAt, string secret)
    {
        Span<byte> bytes = stackalloc byte[TotalLength];
        bytes[0] = version;
        id.TryWriteBytes(bytes[1..17], bigEndian: true, out _);
        BinaryPrimitives.WriteUInt32BigEndian(bytes[17..21], checked((uint)expiresAt.ToUnixTimeSeconds()));
        ComputeMac(secret, bytes[..SignedLength], bytes[SignedLength..]);
        return Base64Url.EncodeToString(bytes);
    }

    public static bool TryParse(byte version, string? token, string secret, out Guid id, out DateTimeOffset expiresAt)
    {
        id = default;
        expiresAt = default;
        if (token is null || token.Length != Base64Url.GetEncodedLength(TotalLength))
        {
            return false;
        }

        Span<byte> bytes = stackalloc byte[TotalLength];
        // The status-returning overload: the Try... one throws on characters outside the alphabet,
        // and this input comes straight from the internet.
        if (Base64Url.DecodeFromChars(token, bytes, out _, out var written) != OperationStatus.Done
            || written != TotalLength
            || bytes[0] != version)
        {
            return false;
        }

        Span<byte> expected = stackalloc byte[MacLength];
        ComputeMac(secret, bytes[..SignedLength], expected);
        // Constant-time comparison, so response timing reveals nothing about the expected MAC.
        if (!CryptographicOperations.FixedTimeEquals(expected, bytes[SignedLength..]))
        {
            return false;
        }

        id = new Guid(bytes[1..17], bigEndian: true);
        expiresAt = DateTimeOffset.FromUnixTimeSeconds(BinaryPrimitives.ReadUInt32BigEndian(bytes[17..21]));
        return true;
    }

    private static void ComputeMac(string secret, ReadOnlySpan<byte> data, Span<byte> destination)
    {
        Span<byte> full = stackalloc byte[HMACSHA256.HashSizeInBytes];
        HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), data, full);
        full[..MacLength].CopyTo(destination);
    }
}
