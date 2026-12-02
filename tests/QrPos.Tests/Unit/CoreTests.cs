using QrPos.Core;

namespace QrPos.Tests.Unit;

public sealed class CustomerCodeTests
{
    private const string Secret = "unit-test-token-secret-0123456789abcdef";
    private static readonly Guid Id = Guid.Parse("4f1d2c3b-5a69-4e7f-8a9b-0c1d2e3f4a5b");
    private static readonly DateTimeOffset Expiry = new(2026, 12, 2, 20, 1, 0, TimeSpan.Zero);

    [Fact]
    public void Round_trip_with_or_without_the_prefix()
    {
        var code = CustomerCode.Create(Id, Expiry, Secret);

        Assert.StartsWith(CustomerCode.QrPrefix, code);
        Assert.True(CustomerCode.TryParse(code, Secret, out var id, out var expiresAt));
        Assert.Equal((Id, Expiry), (id, expiresAt));
        Assert.True(CustomerCode.TryParse(code[CustomerCode.QrPrefix.Length..], Secret, out _, out _));
    }

    [Fact]
    public void A_payment_link_token_is_not_a_customer_code_and_the_other_way_round()
    {
        var paymentToken = PaymentToken.Create(Id, Expiry, Secret);
        var customerToken = CustomerCode.Create(Id, Expiry, Secret)[CustomerCode.QrPrefix.Length..];

        Assert.False(CustomerCode.TryParse(paymentToken, Secret, out _, out _));
        Assert.False(CustomerCode.TryParse(CustomerCode.QrPrefix + paymentToken, Secret, out _, out _));
        Assert.False(PaymentToken.TryParse(customerToken, Secret, out _, out _));
    }

    [Fact]
    public void Another_secret_or_a_changed_character_invalidates_the_code()
    {
        var code = CustomerCode.Create(Id, Expiry, Secret);

        Assert.False(CustomerCode.TryParse(code, Secret + "x", out _, out _));
        var last = code[^1] == 'A' ? 'B' : 'A';
        Assert.False(CustomerCode.TryParse(code[..^1] + last, Secret, out _, out _));
    }
}

public sealed class PaymentTokenTests
{
    private const string Secret = "unit-test-token-secret-0123456789abcdef";
    private static readonly Guid Id = Guid.Parse("019a7f3e-2b1c-7d4e-8f90-1234567890ab");
    private static readonly DateTimeOffset Expiry = new(2026, 11, 13, 12, 2, 0, TimeSpan.Zero);

    [Fact]
    public void Round_trip_returns_the_payment_and_expiry()
    {
        var token = PaymentToken.Create(Id, Expiry, Secret);

        Assert.True(PaymentToken.TryParse(token, Secret, out var id, out var expiresAt));
        Assert.Equal(Id, id);
        Assert.Equal(Expiry, expiresAt);
    }

    [Fact]
    public void Token_is_50_url_safe_characters()
    {
        var token = PaymentToken.Create(Id, Expiry, Secret);

        Assert.Equal(50, token.Length);
        Assert.All(token, c => Assert.True(char.IsAsciiLetterOrDigit(c) || c is '-' or '_'));
    }

    [Fact]
    public void Changing_any_character_invalidates_the_token()
    {
        var token = PaymentToken.Create(Id, Expiry, Secret);

        for (var i = 0; i < token.Length; i++)
        {
            var changed = token[..i] + (token[i] == 'A' ? 'B' : 'A') + token[(i + 1)..];
            Assert.False(PaymentToken.TryParse(changed, Secret, out _, out _), $"position {i}");
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not a token")]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    [InlineData("!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!")]
    public void Garbage_is_rejected(string? token)
    {
        Assert.False(PaymentToken.TryParse(token, Secret, out _, out _));
    }

    [Fact]
    public void A_token_signed_with_another_secret_is_rejected()
    {
        var token = PaymentToken.Create(Id, Expiry, "another-secret-0123456789abcdef-0123456789");

        Assert.False(PaymentToken.TryParse(token, Secret, out _, out _));
    }
}

public sealed class RequestSignatureTests
{
    private const string Secret = "unit-test-terminal-secret-0123456789abcdef";
    private static readonly DateTimeOffset Now = DateTimeOffset.FromUnixTimeSeconds(1_794_571_200);
    private static readonly TimeSpan Tolerance = TimeSpan.FromMinutes(5);

    [Fact]
    public void Known_value_matches_the_gateway_implementation()
    {
        // The Python gateway has a test with the same inputs and the same expected value.
        var signature = RequestSignature.Compute(Secret, "1794571200", "post", "/api/terminal/payments/abc/cancel", []);

        Assert.Equal("sha256=4c86669b5b4aea47edbaecc833b66c93ea19c690dbecb485376462b723a7bffa", signature);
    }

    [Fact]
    public void A_fresh_correct_signature_is_valid()
    {
        var signature = RequestSignature.Compute(Secret, "1794571200", "GET", "/api/terminal/state", []);

        Assert.True(RequestSignature.IsValid(Secret, "1794571200", signature, "GET", "/api/terminal/state", [], Now, Tolerance));
    }

    [Theory]
    [InlineData("GET", "/api/terminal/state", "1794571200", 0)]      // baseline: valid
    [InlineData("POST", "/api/terminal/state", "1794571200", 1)]     // other method
    [InlineData("GET", "/api/terminal/other", "1794571200", 1)]      // other path
    [InlineData("GET", "/api/terminal/state", "1794571201", 1)]      // other timestamp
    public void Method_path_and_timestamp_are_all_signed(string method, string path, string timestamp, int expectInvalid)
    {
        var signature = RequestSignature.Compute(Secret, "1794571200", "GET", "/api/terminal/state", []);

        var valid = RequestSignature.IsValid(Secret, timestamp, signature, method, path, [], Now, Tolerance);

        Assert.Equal(expectInvalid == 0, valid);
    }

    [Theory]
    [InlineData(-301)]
    [InlineData(301)]
    public void A_timestamp_outside_the_tolerance_is_rejected(int offsetSeconds)
    {
        var timestamp = (Now.ToUnixTimeSeconds() + offsetSeconds).ToString();
        var signature = RequestSignature.Compute(Secret, timestamp, "GET", "/x", []);

        Assert.False(RequestSignature.IsValid(Secret, timestamp, signature, "GET", "/x", [], Now, Tolerance));
    }

    [Theory]
    [InlineData(null, "sha256=00")]
    [InlineData("", "sha256=00")]
    [InlineData("not-a-number", "sha256=00")]
    [InlineData("1794571200", null)]
    [InlineData("1794571200", "")]
    public void Missing_or_malformed_headers_are_rejected(string? timestamp, string? signature)
    {
        Assert.False(RequestSignature.IsValid(Secret, timestamp, signature, "GET", "/x", [], Now, Tolerance));
    }
}

public sealed class MoneyTests
{
    [Theory]
    [InlineData("450", 45000)]
    [InlineData("450.5", 45050)]
    [InlineData("450.50", 45050)]
    [InlineData("0.01", 1)]
    [InlineData("999999999.99", 99999999999)]
    public void Parses_decimal_strings_to_minor_units(string text, long expected)
    {
        Assert.True(Money.TryParseMinor(text, out var minor));
        Assert.Equal(expected, minor);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(".5")]
    [InlineData("5.")]
    [InlineData("1.234")]
    [InlineData("1,5")]
    [InlineData("-1")]
    [InlineData("+1")]
    [InlineData(" 1")]
    [InlineData("1e3")]
    [InlineData("١٢٣")]            // non-ASCII digits
    [InlineData("1234567890")]     // too many whole digits
    public void Rejects_everything_else(string? text)
    {
        Assert.False(Money.TryParseMinor(text, out _));
    }

    [Theory]
    [InlineData(45000, "450.00")]
    [InlineData(45050, "450.50")]
    [InlineData(1, "0.01")]
    [InlineData(100, "1.00")]
    public void Formats_minor_units(long minor, string expected)
    {
        Assert.Equal(expected, Money.Format(minor));
    }
}

public sealed class PaymentTests
{
    private static readonly DateTimeOffset Created = new(2026, 11, 13, 12, 0, 0, TimeSpan.Zero);

    private static Payment Pending() => new(
        Guid.NewGuid(), "t", 100, "RSD", PaymentStatus.Pending, "ABC234", Created, Created.AddSeconds(120), null, null);

    [Fact]
    public void A_pending_payment_is_pending_until_its_deadline()
    {
        var payment = Pending();

        Assert.Equal(PaymentStatus.Pending, payment.StatusAt(Created.AddSeconds(119)));
        Assert.Equal(1, payment.SecondsLeftAt(Created.AddSeconds(119)));
        Assert.Null(payment.CompletedAtAt(Created.AddSeconds(119)));
    }

    [Fact]
    public void At_the_deadline_it_counts_as_expired_even_if_the_row_still_says_pending()
    {
        var payment = Pending();

        Assert.Equal(PaymentStatus.Expired, payment.StatusAt(Created.AddSeconds(120)));
        Assert.Equal(0, payment.SecondsLeftAt(Created.AddSeconds(120)));
        Assert.Equal(payment.ExpiresAt, payment.CompletedAtAt(Created.AddSeconds(500)));
    }

    [Fact]
    public void A_finished_payment_keeps_its_status_forever()
    {
        var paid = Pending() with { Status = PaymentStatus.Paid, CompletedAt = Created.AddSeconds(30) };

        Assert.Equal(PaymentStatus.Paid, paid.StatusAt(Created.AddDays(1)));
        Assert.Equal(Created.AddSeconds(30), paid.CompletedAtAt(Created.AddDays(1)));
    }
}
