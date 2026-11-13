using System.Globalization;

namespace QrPos.Core;

/// <summary>
/// Amounts travel as decimal strings ("450.00") and are stored as whole minor units (45000),
/// so no floating point value ever holds money.
/// </summary>
public static class Money
{
    public static bool TryParseMinor(string? text, out long minor)
    {
        minor = 0;
        if (string.IsNullOrEmpty(text) || text.Length > 12)
        {
            return false;
        }

        var dot = text.IndexOf('.');
        var whole = dot < 0 ? text : text[..dot];
        var fraction = dot < 0 ? "" : text[(dot + 1)..];
        if (whole.Length is 0 or > 9
            || fraction.Length > 2
            || (dot >= 0 && fraction.Length == 0)
            || !whole.All(char.IsAsciiDigit)
            || !fraction.All(char.IsAsciiDigit))
        {
            return false;
        }

        minor = long.Parse(whole, CultureInfo.InvariantCulture) * 100
            + (fraction.Length == 0 ? 0 : long.Parse(fraction.PadRight(2, '0'), CultureInfo.InvariantCulture));
        return true;
    }

    public static string Format(long minor) =>
        string.Create(CultureInfo.InvariantCulture, $"{minor / 100}.{minor % 100:00}");
}
