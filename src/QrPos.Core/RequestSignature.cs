using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace QrPos.Core;

/// <summary>
/// How a terminal (through its gateway) proves who it is: HMAC-SHA256 with the terminal's own secret
/// over "{timestamp}.{METHOD}.{path and query}.{body}".
///
/// Signing the method and path stops a captured request from being replayed against another endpoint,
/// and the timestamp limits how long a captured request stays usable at all.
/// </summary>
public static class RequestSignature
{
    private const string Prefix = "sha256=";

    public static string Compute(string secret, string timestamp, string method, string pathAndQuery, ReadOnlySpan<byte> body)
    {
        using var hmac = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, Encoding.UTF8.GetBytes(secret));
        hmac.AppendData(Encoding.UTF8.GetBytes($"{timestamp}.{method.ToUpperInvariant()}.{pathAndQuery}."));
        hmac.AppendData(body);
        return Prefix + Convert.ToHexStringLower(hmac.GetHashAndReset());
    }

    public static bool IsValid(
        string secret,
        string? timestamp,
        string? signature,
        string method,
        string pathAndQuery,
        ReadOnlySpan<byte> body,
        DateTimeOffset now,
        TimeSpan tolerance)
    {
        if (string.IsNullOrEmpty(signature)
            || !long.TryParse(timestamp, NumberStyles.None, CultureInfo.InvariantCulture, out var unixSeconds)
            || Math.Abs(now.ToUnixTimeSeconds() - unixSeconds) > tolerance.TotalSeconds)
        {
            return false;
        }

        return CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(Compute(secret, timestamp!, method, pathAndQuery, body)),
            Encoding.UTF8.GetBytes(signature));
    }
}
