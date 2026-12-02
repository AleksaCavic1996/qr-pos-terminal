using System.Net;
using System.Net.Http.Json;
using QrPos.Api;

namespace QrPos.Tests.Api;

[Collection(ApiCollection.Name)]
public sealed class PaymentApiTests(ApiFixture api)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // ---- creating ---------------------------------------------------------

    [Fact]
    public async Task Create_returns_a_pending_payment_with_a_signed_link()
    {
        var terminal = api.NextTerminal();

        using var response = await api.Cashier().SendAsync(ApiFixture.CreateRequest(terminal, "450.00", "key-1"), Ct);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var payment = (await response.Content.ReadFromJsonAsync<PaymentResponse>(Ct))!;
        Assert.Equal("Pending", payment.Status);
        Assert.Equal("450.00", payment.Amount);
        Assert.Equal("RSD", payment.Currency);
        Assert.Equal(ApiFixture.LifetimeSeconds, payment.SecondsLeft);
        Assert.Equal(6, payment.Reference.Length);
        Assert.StartsWith(ApiFixture.PayUrlBase, payment.PayUrl);
        Assert.Equal(50, ApiFixture.TokenOf(payment).Length);   // short enough for a small QR code
        Assert.Equal($"/api/payments/{payment.Id}", response.Headers.Location?.ToString());
    }

    [Fact]
    public async Task Repeating_a_create_request_returns_the_first_payment()
    {
        var terminal = api.NextTerminal();
        var cashier = api.Cashier();

        using var first = await cashier.SendAsync(ApiFixture.CreateRequest(terminal, "100.00", "same-key"), Ct);
        using var second = await cashier.SendAsync(ApiFixture.CreateRequest(terminal, "100.00", "same-key"), Ct);

        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        var a = (await first.Content.ReadFromJsonAsync<PaymentResponse>(Ct))!;
        var b = (await second.Content.ReadFromJsonAsync<PaymentResponse>(Ct))!;
        Assert.Equal(a.Id, b.Id);
    }

    [Fact]
    public async Task Reusing_an_idempotency_key_for_a_different_amount_is_rejected()
    {
        var terminal = api.NextTerminal();
        var cashier = api.Cashier();

        using var first = await cashier.SendAsync(ApiFixture.CreateRequest(terminal, "100.00", "same-key"), Ct);
        using var second = await cashier.SendAsync(ApiFixture.CreateRequest(terminal, "200.00", "same-key"), Ct);

        Assert.Equal(HttpStatusCode.UnprocessableEntity, second.StatusCode);
        Assert.Equal("idempotency_key_reused", await ApiFixture.ProblemCodeAsync(second));
    }

    [Fact]
    public async Task A_terminal_shows_one_payment_at_a_time()
    {
        var terminal = api.NextTerminal();
        await api.CreateAsync(terminal);

        using var second = await api.Cashier().SendAsync(ApiFixture.CreateRequest(terminal, "20.00", "another-key"), Ct);

        Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);
        Assert.Equal("terminal_busy", await ApiFixture.ProblemCodeAsync(second));
    }

    [Fact]
    public async Task Simultaneous_creates_for_one_terminal_produce_one_payment()
    {
        var terminal = api.NextTerminal();
        var cashier = api.Cashier();

        var responses = await Task.WhenAll(Enumerable.Range(0, 8).Select(i =>
            cashier.SendAsync(ApiFixture.CreateRequest(terminal, "10.00", $"race-{i}"), Ct)));

        Assert.Single(responses, r => r.StatusCode == HttpStatusCode.Created);
        Assert.Equal(7, responses.Count(r => r.StatusCode == HttpStatusCode.Conflict));
    }

    [Theory]
    [InlineData("0")]
    [InlineData("0.00")]
    [InlineData("-5")]
    [InlineData("1.234")]
    [InlineData("1,50")]
    [InlineData("abc")]
    [InlineData("")]
    [InlineData("1000000.01")]
    public async Task Create_rejects_a_bad_amount(string amount)
    {
        using var response = await api.Cashier().SendAsync(
            ApiFixture.CreateRequest(new TestTerminal("test-term-00", ""), amount, Guid.NewGuid().ToString()), Ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("invalid_amount", await ApiFixture.ProblemCodeAsync(response));
    }

    [Fact]
    public async Task Create_rejects_an_unsupported_currency_an_unknown_terminal_and_a_missing_key()
    {
        var cashier = api.Cashier();
        var known = new TestTerminal("test-term-00", "");

        using var currency = await cashier.SendAsync(ApiFixture.CreateRequest(known, "5.00", "k", currency: "EUR"), Ct);
        Assert.Equal("invalid_currency", await ApiFixture.ProblemCodeAsync(currency));

        using var terminal = await cashier.SendAsync(ApiFixture.CreateRequest(new TestTerminal("nope", ""), "5.00", "k"), Ct);
        Assert.Equal(HttpStatusCode.NotFound, terminal.StatusCode);
        Assert.Equal("unknown_terminal", await ApiFixture.ProblemCodeAsync(terminal));

        using var noKey = await cashier.PostAsJsonAsync("/api/payments", new CreatePaymentRequest(known.Id, "5.00", "RSD"), Ct);
        Assert.Equal(HttpStatusCode.BadRequest, noKey.StatusCode);
        Assert.Equal("idempotency_key_required", await ApiFixture.ProblemCodeAsync(noKey));
    }

    // ---- cashier sign-in --------------------------------------------------

    [Fact]
    public async Task Cashier_endpoints_need_a_valid_token()
    {
        var now = api.Clock.GetUtcNow();
        var clients = new[]
        {
            api.Anonymous(),
            api.WithToken("not-a-token"),
            api.WithToken(ApiFixture.CashierToken(now, signingKey: "another-signing-key-0123456789abcdef-0123456789")),
            api.WithToken(ApiFixture.CashierToken(now.AddHours(-9))),      // issued for 8 hours
        };

        foreach (var client in clients)
        {
            using var create = await client.SendAsync(
                ApiFixture.CreateRequest(new TestTerminal("test-term-00", ""), "5.00", "k"), Ct);
            using var list = await client.GetAsync("/api/payments", Ct);
            using var terminals = await client.GetAsync("/api/terminals", Ct);
            Assert.Equal(HttpStatusCode.Unauthorized, create.StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized, list.StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized, terminals.StatusCode);
        }

        using var almostExpired = await api.WithToken(ApiFixture.CashierToken(now.AddHours(-7))).GetAsync("/api/terminals", Ct);
        Assert.Equal(HttpStatusCode.OK, almostExpired.StatusCode);
    }

    [Fact]
    public async Task Sign_in_gives_a_working_token_rejects_a_wrong_password_and_is_rate_limited()
    {
        // One test, because all three share the sign-in rate limit and must run in this order.
        var client = api.Anonymous();

        using var good = await client.PostAsJsonAsync("/api/auth/login", new LoginRequest(ApiFixture.CashierPassword), Ct);
        Assert.Equal(HttpStatusCode.OK, good.StatusCode);
        var login = (await good.Content.ReadFromJsonAsync<LoginResponse>(Ct))!;
        Assert.Equal(api.Clock.GetUtcNow().AddHours(8), login.ExpiresAt);
        using var terminals = await api.WithToken(login.Token).GetAsync("/api/terminals", Ct);
        Assert.Equal(HttpStatusCode.OK, terminals.StatusCode);

        using var bad = await client.PostAsJsonAsync("/api/auth/login", new LoginRequest("guess"), Ct);
        Assert.Equal(HttpStatusCode.Unauthorized, bad.StatusCode);
        Assert.Equal("invalid_credentials", await ApiFixture.ProblemCodeAsync(bad));

        // Five attempts a minute: two are used, so the limit is hit within the next four.
        var statuses = new List<HttpStatusCode>();
        for (var i = 0; i < 4; i++)
        {
            using var attempt = await client.PostAsJsonAsync("/api/auth/login", new LoginRequest("guess"), Ct);
            statuses.Add(attempt.StatusCode);
        }

        Assert.Equal(HttpStatusCode.TooManyRequests, statuses[^1]);
        Assert.Equal(3, statuses.Count(s => s == HttpStatusCode.Unauthorized));
    }

    [Fact]
    public async Task Behind_the_proxy_sign_in_is_limited_per_caller_and_the_caller_cannot_pick_its_address()
    {
        // The proxy appends the real caller as the last entry; anything before it came from the client.
        async Task<HttpStatusCode> AttemptAsync(string forwardedFor)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/api/auth/login")
            {
                Content = JsonContent.Create(new LoginRequest("guess")),
            };
            request.Headers.Add("X-Forwarded-For", forwardedFor);
            using var response = await api.Anonymous().SendAsync(request, Ct);
            return response.StatusCode;
        }

        for (var i = 0; i < 5; i++)
        {
            Assert.Equal(HttpStatusCode.Unauthorized, await AttemptAsync("203.0.113.10"));
        }

        Assert.Equal(HttpStatusCode.TooManyRequests, await AttemptAsync("203.0.113.10"));
        // A made-up address in front of the real one does not open a fresh bucket.
        Assert.Equal(HttpStatusCode.TooManyRequests, await AttemptAsync("198.51.100.7, 203.0.113.10"));
        // Another caller has its own limit.
        Assert.Equal(HttpStatusCode.Unauthorized, await AttemptAsync("203.0.113.11"));
    }

    [Fact]
    public async Task The_cashier_lists_terminals_and_recent_payments_newest_first()
    {
        var terminal = api.NextTerminal();
        var cashier = api.Cashier();
        var first = await api.CreateAsync(terminal, "10.00");
        using var cancel = await cashier.PostAsync($"/api/payments/{first.Id}/cancel", null, Ct);
        api.Clock.Advance(TimeSpan.FromSeconds(1));
        var second = await api.CreateAsync(terminal, "20.00");

        var terminals = (await cashier.GetFromJsonAsync<TerminalResponse[]>("/api/terminals", Ct))!;
        Assert.Contains(terminals, t => t.Id == terminal.Id && t.Name.StartsWith("Test shop"));

        var mine = (await cashier.GetFromJsonAsync<PaymentResponse[]>($"/api/payments?terminalId={terminal.Id}", Ct))!;
        Assert.Equal([second.Id, first.Id], mine.Select(p => p.Id));
        Assert.Equal(["Pending", "Cancelled"], mine.Select(p => p.Status));

        var limited = (await cashier.GetFromJsonAsync<PaymentResponse[]>("/api/payments?limit=1", Ct))!;
        Assert.Single(limited);
    }

    // ---- paying -----------------------------------------------------------

    [Fact]
    public async Task The_customer_sees_the_payment_and_pays_it()
    {
        var terminal = api.NextTerminal();
        var payment = await api.CreateAsync(terminal, "1250.50");
        var token = ApiFixture.TokenOf(payment);
        var customer = api.Anonymous();

        var page = (await customer.GetFromJsonAsync<PayPageResponse>($"/api/pay/{token}", Ct))!;
        Assert.Equal("1250.50", page.Amount);
        Assert.Equal(payment.Reference, page.Reference);
        Assert.Equal("Pending", page.Status);
        Assert.StartsWith("Test shop", page.Merchant);

        using var confirm = await customer.PostAsync($"/api/pay/{token}/confirm", null, Ct);
        Assert.Equal(HttpStatusCode.OK, confirm.StatusCode);

        var after = (await api.Cashier().GetFromJsonAsync<PaymentResponse>($"/api/payments/{payment.Id}", Ct))!;
        Assert.Equal("Paid", after.Status);
        Assert.Equal(api.Clock.GetUtcNow(), after.CompletedAt);
        Assert.Equal(0, after.SecondsLeft);
    }

    [Fact]
    public async Task A_payment_cannot_be_paid_twice()
    {
        var payment = await api.CreateAsync(api.NextTerminal());
        var token = ApiFixture.TokenOf(payment);
        var customer = api.Anonymous();

        using var first = await customer.PostAsync($"/api/pay/{token}/confirm", null, Ct);
        using var second = await customer.PostAsync($"/api/pay/{token}/confirm", null, Ct);

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);
        Assert.Equal("already_paid", await ApiFixture.ProblemCodeAsync(second));
    }

    [Fact]
    public async Task Simultaneous_confirmations_pay_once()
    {
        var payment = await api.CreateAsync(api.NextTerminal());
        var token = ApiFixture.TokenOf(payment);
        var customer = api.Anonymous();

        var responses = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ =>
            customer.PostAsync($"/api/pay/{token}/confirm", null, Ct)));

        Assert.Single(responses, r => r.StatusCode == HttpStatusCode.OK);
        Assert.Equal(9, responses.Count(r => r.StatusCode == HttpStatusCode.Conflict));
    }

    [Fact]
    public async Task A_forged_or_damaged_link_is_unknown()
    {
        var payment = await api.CreateAsync(api.NextTerminal());
        var token = ApiFixture.TokenOf(payment);
        var customer = api.Anonymous();
        var damaged = (token[0] == 'A' ? 'B' : 'A') + token[1..];
        var foreign = QrPos.Core.PaymentToken.Create(payment.Id, payment.ExpiresAt, "someone-elses-secret-0123456789abcdef");

        foreach (var bad in new[] { damaged, foreign, "short", new string('A', 50) })
        {
            using var page = await customer.GetAsync($"/api/pay/{bad}", Ct);
            using var confirm = await customer.PostAsync($"/api/pay/{bad}/confirm", null, Ct);
            Assert.Equal(HttpStatusCode.NotFound, page.StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, confirm.StatusCode);
            Assert.Equal("unknown_link", await ApiFixture.ProblemCodeAsync(confirm));
        }

        var untouched = (await api.Cashier().GetFromJsonAsync<PaymentResponse>($"/api/payments/{payment.Id}", Ct))!;
        Assert.Equal("Pending", untouched.Status);
    }

    // ---- expiry -----------------------------------------------------------

    [Fact]
    public async Task An_unpaid_payment_expires_and_frees_the_terminal()
    {
        var terminal = api.NextTerminal();
        var payment = await api.CreateAsync(terminal);
        var token = ApiFixture.TokenOf(payment);

        api.Clock.Advance(TimeSpan.FromSeconds(ApiFixture.LifetimeSeconds));

        // Too late to pay, and every read says so, although nothing has swept the row yet.
        using var confirm = await api.Anonymous().PostAsync($"/api/pay/{token}/confirm", null, Ct);
        Assert.Equal(HttpStatusCode.Conflict, confirm.StatusCode);
        Assert.Equal("expired", await ApiFixture.ProblemCodeAsync(confirm));

        var read = (await api.Cashier().GetFromJsonAsync<PaymentResponse>($"/api/payments/{payment.Id}", Ct))!;
        Assert.Equal("Expired", read.Status);
        Assert.Equal(payment.ExpiresAt, read.CompletedAt);
        Assert.Equal(QrPos.Core.PaymentStatus.Pending, (await api.Repository.GetAsync(payment.Id, Ct))!.Status);

        // The terminal is free again without waiting for the sweep.
        var next = await api.CreateAsync(terminal, "99.00");
        Assert.Equal("Pending", next.Status);
        Assert.Equal(QrPos.Core.PaymentStatus.Expired, (await api.Repository.GetAsync(payment.Id, Ct))!.Status);
    }

    [Fact]
    public async Task The_sweep_marks_overdue_payments_expired()
    {
        var payment = await api.CreateAsync(api.NextTerminal());
        api.Clock.Advance(TimeSpan.FromSeconds(ApiFixture.LifetimeSeconds + 1));

        var swept = await api.Repository.ExpireOverdueAsync(api.Clock.GetUtcNow(), Ct);

        Assert.True(swept >= 1);
        var stored = (await api.Repository.GetAsync(payment.Id, Ct))!;
        Assert.Equal(QrPos.Core.PaymentStatus.Expired, stored.Status);
        Assert.Equal(stored.ExpiresAt, stored.CompletedAt);
    }

    // ---- cancelling -------------------------------------------------------

    [Fact]
    public async Task The_cashier_cancels_and_the_customer_can_no_longer_pay()
    {
        var payment = await api.CreateAsync(api.NextTerminal());

        using var cancel = await api.Cashier().PostAsync($"/api/payments/{payment.Id}/cancel", null, Ct);
        Assert.Equal(HttpStatusCode.OK, cancel.StatusCode);
        Assert.Equal("Cancelled", (await cancel.Content.ReadFromJsonAsync<PaymentResponse>(Ct))!.Status);

        using var confirm = await api.Anonymous().PostAsync($"/api/pay/{ApiFixture.TokenOf(payment)}/confirm", null, Ct);
        Assert.Equal(HttpStatusCode.Conflict, confirm.StatusCode);
        Assert.Equal("cancelled", await ApiFixture.ProblemCodeAsync(confirm));
    }

    [Fact]
    public async Task The_terminal_cancels_its_own_payment_and_a_retry_gets_the_same_answer()
    {
        var terminal = api.NextTerminal();
        var payment = await api.CreateAsync(terminal);
        var path = $"/api/terminal/payments/{payment.Id}/cancel";
        var client = api.Anonymous();

        using var first = await client.SendAsync(api.Signed(terminal, HttpMethod.Post, path), Ct);
        using var retry = await client.SendAsync(api.Signed(terminal, HttpMethod.Post, path), Ct);

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(HttpStatusCode.OK, retry.StatusCode);
        Assert.Equal("Cancelled", (await retry.Content.ReadFromJsonAsync<PaymentResponse>(Ct))!.Status);
        Assert.Equal("terminal", (await api.Repository.GetAsync(payment.Id, Ct))!.CancelledBy);
    }

    [Fact]
    public async Task A_terminal_cannot_cancel_another_terminals_payment_or_a_paid_one()
    {
        var owner = api.NextTerminal();
        var other = api.NextTerminal();
        var payment = await api.CreateAsync(owner);
        var path = $"/api/terminal/payments/{payment.Id}/cancel";
        var client = api.Anonymous();

        using var foreign = await client.SendAsync(api.Signed(other, HttpMethod.Post, path), Ct);
        Assert.Equal(HttpStatusCode.NotFound, foreign.StatusCode);

        using var pay = await client.PostAsync($"/api/pay/{ApiFixture.TokenOf(payment)}/confirm", null, Ct);
        pay.EnsureSuccessStatusCode();

        using var tooLate = await client.SendAsync(api.Signed(owner, HttpMethod.Post, path), Ct);
        Assert.Equal(HttpStatusCode.Conflict, tooLate.StatusCode);
        Assert.Equal("already_paid", await ApiFixture.ProblemCodeAsync(tooLate));
    }

    // ---- terminal ---------------------------------------------------------

    [Fact]
    public async Task The_terminal_state_follows_the_payment()
    {
        var terminal = api.NextTerminal();
        var client = api.Anonymous();

        async Task<TerminalStateResponse> StateAsync()
        {
            using var response = await client.SendAsync(api.Signed(terminal, HttpMethod.Get, "/api/terminal/state"), Ct);
            response.EnsureSuccessStatusCode();
            return (await response.Content.ReadFromJsonAsync<TerminalStateResponse>(Ct))!;
        }

        Assert.Null((await StateAsync()).Payment);

        var payment = await api.CreateAsync(terminal, "300.00");
        api.Clock.Advance(TimeSpan.FromSeconds(20));
        var pending = await StateAsync();
        Assert.Equal(payment.Id, pending.Payment!.Id);
        Assert.Equal("Pending", pending.Payment.Status);
        Assert.Equal(ApiFixture.LifetimeSeconds - 20, pending.Payment.SecondsLeft);
        Assert.Equal(payment.PayUrl, pending.Payment.PayUrl);
        Assert.Equal(api.Clock.GetUtcNow(), pending.ServerTime);

        using var pay = await client.PostAsync($"/api/pay/{ApiFixture.TokenOf(payment)}/confirm", null, Ct);
        pay.EnsureSuccessStatusCode();
        Assert.Equal("Paid", (await StateAsync()).Payment!.Status);
    }

    [Fact]
    public async Task Terminal_endpoints_reject_a_bad_signature()
    {
        var terminal = api.NextTerminal();
        var client = api.Anonymous();
        const string path = "/api/terminal/state";
        var now = api.Clock.GetUtcNow();

        var bad = new[]
        {
            api.Signed(terminal, HttpMethod.Get, path, secret: "wrong-secret-0123456789abcdef-0123456789"),
            api.Signed(terminal, HttpMethod.Get, path, at: now.AddMinutes(-6)),            // captured and replayed later
            api.Signed(terminal, HttpMethod.Get, path, at: now.AddMinutes(6)),
            api.Signed(terminal, HttpMethod.Get, path, signedPath: "/api/terminal/other"),  // signed for another endpoint
            api.Signed(new TestTerminal("nope", terminal.Secret), HttpMethod.Get, path),
            new HttpRequestMessage(HttpMethod.Get, path),
        };

        foreach (var request in bad)
        {
            using var response = await client.SendAsync(request, Ct);
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
            Assert.Equal("invalid_signature", await ApiFixture.ProblemCodeAsync(response));
        }

        using var good = await client.SendAsync(api.Signed(terminal, HttpMethod.Get, path, at: now.AddMinutes(-4)), Ct);
        Assert.Equal(HttpStatusCode.OK, good.StatusCode);
    }

    [Fact]
    public async Task Health_endpoints_answer()
    {
        var client = api.Anonymous();
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health/live", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health/ready", Ct)).StatusCode);
    }
}
