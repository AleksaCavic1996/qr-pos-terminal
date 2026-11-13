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
    private const int SignedLength = 21;
    private const int MacLength = 16;
    private const int TotalLength = SignedLength + MacLength;

    public static string Create(Guid paymentId, DateTimeOffset expiresAt, string secret)
    {
        Span<byte> bytes = stackalloc byte[TotalLength];
        bytes[0] = Version;
        paymentId.TryWriteBytes(bytes[1..17], bigEndian: true, out _);
        BinaryPrimitives.WriteUInt32BigEndian(bytes[17..21], checked((uint)expiresAt.ToUnixTimeSeconds()));
        ComputeMac(secret, bytes[..SignedLength], bytes[SignedLength..]);
        return Base64Url.EncodeToString(bytes);
    }

    public static bool TryParse(string? token, string secret, out Guid paymentId, out DateTimeOffset expiresAt)
    {
        paymentId = default;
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
            || bytes[0] != Version)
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

        paymentId = new Guid(bytes[1..17], bigEndian: true);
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
