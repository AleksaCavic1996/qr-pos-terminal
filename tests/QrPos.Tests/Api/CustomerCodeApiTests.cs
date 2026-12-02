using System.Net;
using System.Net.Http.Json;
using QrPos.Api;
using QrPos.Core;

namespace QrPos.Tests.Api;

/// <summary>Customer-presented mode: the terminal's camera reads a one-time code from the customer's phone.</summary>
[Collection(ApiCollection.Name)]
public sealed class CustomerCodeApiTests(ApiFixture api)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task<CustomerCodeStatusResponse> StatusAsync(string code)
    {
        var token = code[CustomerCode.QrPrefix.Length..];
        return (await api.Anonymous().GetFromJsonAsync<CustomerCodeStatusResponse>($"/api/customer/codes/{token}", Ct))!;
    }

    private async Task<PaymentResponse> ReadAsync(Guid id) =>
        (await api.Cashier().GetFromJsonAsync<PaymentResponse>($"/api/payments/{id}", Ct))!;

    [Fact]
    public async Task A_code_read_by_the_camera_pays_the_payment_on_that_terminal()
    {
        var terminal = api.NextTerminal();
        var payment = await api.CreateAsync(terminal, "8774.00");
        var code = await api.IssueCodeAsync();

        using var response = await api.Factory.CreateClient().SendAsync(api.PayWithCode(terminal, payment.Id, code), Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var paid = await ReadAsync(payment.Id);
        Assert.Equal(("Paid", "code"), (paid.Status, paid.PaidWith));

        var status = await StatusAsync(code);
        Assert.Equal("Used", status.Status);
        Assert.Equal(("8774.00", "RSD", payment.Reference), (status.Amount, status.Currency, status.Reference));
        Assert.StartsWith("Test shop", status.Merchant);

        await api.Dispatcher.DispatchDueAsync(Ct);
        Assert.Contains(api.Receiver.For(payment.Id), d => d.Type == PaymentEvents.Captured);
    }

    [Fact]
    public async Task A_payment_made_from_the_link_says_so()
    {
        var payment = await api.CreateAsync(api.NextTerminal());
        using var confirm = await api.Anonymous().PostAsync($"/api/pay/{ApiFixture.TokenOf(payment)}/confirm", null, Ct);
        confirm.EnsureSuccessStatusCode();

        Assert.Equal("link", (await ReadAsync(payment.Id)).PaidWith);
    }

    [Fact]
    public async Task A_code_pays_only_once()
    {
        var first = api.NextTerminal();
        var second = api.NextTerminal();
        var code = await api.IssueCodeAsync();
        var paid = await api.CreateAsync(first);
        using var ok = await api.Factory.CreateClient().SendAsync(api.PayWithCode(first, paid.Id, code), Ct);
        ok.EnsureSuccessStatusCode();

        var other = await api.CreateAsync(second);
        using var again = await api.Factory.CreateClient().SendAsync(api.PayWithCode(second, other.Id, code), Ct);

        Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);
        Assert.Equal("code_used", await ApiFixture.ProblemCodeAsync(again));
        Assert.Equal("Pending", (await ReadAsync(other.Id)).Status);
    }

    [Fact]
    public async Task The_same_code_read_at_two_terminals_at_once_pays_one_payment()
    {
        var code = await api.IssueCodeAsync();
        var terminals = Enumerable.Range(0, 4).Select(_ => api.NextTerminal()).ToList();
        var payments = new List<PaymentResponse>();
        foreach (var terminal in terminals)
        {
            payments.Add(await api.CreateAsync(terminal));
        }

        var responses = await Task.WhenAll(terminals.Select((terminal, i) =>
            api.Factory.CreateClient().SendAsync(api.PayWithCode(terminal, payments[i].Id, code), Ct)));

        Assert.Single(responses, r => r.StatusCode == HttpStatusCode.OK);
        Assert.All(responses.Where(r => r.StatusCode != HttpStatusCode.OK), r => Assert.Equal(HttpStatusCode.Conflict, r.StatusCode));
        var statuses = await Task.WhenAll(payments.Select(p => ReadAsync(p.Id)));
        Assert.Single(statuses, p => p.Status == "Paid");
        foreach (var response in responses)
        {
            response.Dispose();
        }
    }

    [Fact]
    public async Task An_expired_code_is_refused_and_says_so()
    {
        var terminal = api.NextTerminal();
        var code = await api.IssueCodeAsync();
        api.Clock.Advance(TimeSpan.FromSeconds(61));
        var payment = await api.CreateAsync(terminal);

        using var response = await api.Factory.CreateClient().SendAsync(api.PayWithCode(terminal, payment.Id, code), Ct);

        Assert.Equal(HttpStatusCode.Gone, response.StatusCode);
        Assert.Equal("code_expired", await ApiFixture.ProblemCodeAsync(response));
        Assert.Equal("Expired", (await StatusAsync(code)).Status);
    }

    [Theory]
    [InlineData("payment-link")]
    [InlineData("tampered")]
    [InlineData("some other qr code")]
    public async Task Anything_but_a_code_from_this_server_is_refused(string kind)
    {
        var terminal = api.NextTerminal();
        var payment = await api.CreateAsync(terminal);
        var code = await api.IssueCodeAsync();
        var presented = kind switch
        {
            "payment-link" => CustomerCode.QrPrefix + ApiFixture.TokenOf(payment),
            "tampered" => code[..^1] + (code[^1] == 'A' ? 'B' : 'A'),
            _ => "https://example.com/menu",
        };

        using var response = await api.Factory.CreateClient().SendAsync(api.PayWithCode(terminal, payment.Id, presented), Ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("invalid_code", await ApiFixture.ProblemCodeAsync(response));
        Assert.Equal("Pending", (await ReadAsync(payment.Id)).Status);
    }

    [Fact]
    public async Task A_refused_payment_leaves_the_code_unused()
    {
        var terminal = api.NextTerminal();
        var code = await api.IssueCodeAsync();

        // Another terminal's payment: not found, as if it did not exist.
        var foreign = await api.CreateAsync(api.NextTerminal());
        using var notMine = await api.Factory.CreateClient().SendAsync(api.PayWithCode(terminal, foreign.Id, code), Ct);
        Assert.Equal(HttpStatusCode.NotFound, notMine.StatusCode);

        // A payment the cashier already cancelled.
        var cancelled = await api.CreateAsync(terminal);
        using var cancel = await api.Cashier().PostAsync($"/api/payments/{cancelled.Id}/cancel", null, Ct);
        cancel.EnsureSuccessStatusCode();
        using var late = await api.Factory.CreateClient().SendAsync(api.PayWithCode(terminal, cancelled.Id, code), Ct);
        Assert.Equal(HttpStatusCode.Conflict, late.StatusCode);
        Assert.Equal("cancelled", await ApiFixture.ProblemCodeAsync(late));

        // The code is still good for the next payment.
        Assert.Equal("Unused", (await StatusAsync(code)).Status);
        var next = await api.CreateAsync(terminal);
        using var ok = await api.Factory.CreateClient().SendAsync(api.PayWithCode(terminal, next.Id, code), Ct);
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
    }

    [Fact]
    public async Task The_signature_covers_the_code_in_the_body()
    {
        var terminal = api.NextTerminal();
        var payment = await api.CreateAsync(terminal);
        var code = await api.IssueCodeAsync();
        var path = $"/api/terminal/payments/{payment.Id}/pay-with-code";
        var body = System.Text.Encoding.UTF8.GetBytes($$"""{"code":"{{code}}"}""");

        using var swapped = await api.Factory.CreateClient().SendAsync(
            api.Signed(terminal, HttpMethod.Post, path, body: body, signedBody: "{\"code\":\"x\"}"u8.ToArray()), Ct);

        Assert.Equal(HttpStatusCode.Unauthorized, swapped.StatusCode);
        Assert.Equal("Pending", (await ReadAsync(payment.Id)).Status);
    }

    [Fact]
    public async Task Unknown_codes_have_no_status()
    {
        using var response = await api.Anonymous().GetAsync("/api/customer/codes/not-a-code", Ct);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("Unused", (await StatusAsync(await api.IssueCodeAsync())).Status);
    }
}
