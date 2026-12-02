using System.Net.Http.Json;
using System.Net;
using QrPos.Api;
using QrPos.Core;

namespace QrPos.Tests.Api;

[Collection(ApiCollection.Name)]
public sealed class WebhookTests(ApiFixture api)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task PayAsync(PaymentResponse payment)
    {
        using var response = await api.Anonymous().PostAsync($"/api/pay/{ApiFixture.TokenOf(payment)}/confirm", null, Ct);
        response.EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task A_paid_payment_is_reported_as_authorized_then_captured()
    {
        var payment = await api.CreateAsync(api.NextTerminal(), "450.00");
        api.Clock.Advance(TimeSpan.FromSeconds(7));
        await PayAsync(payment);

        await api.Dispatcher.DispatchDueAsync(Ct);

        var deliveries = api.Receiver.For(payment.Id);
        Assert.Equal([PaymentEvents.Authorized, PaymentEvents.Captured], deliveries.Select(d => d.Type).Order());
        Assert.All(deliveries, d =>
        {
            Assert.True(d.SignatureValid);
            Assert.Equal("application/json", d.ContentType);
            Assert.Equal(45000, d.Amount);              // minor units, as the receiver expects
            Assert.Equal("RSD", d.Currency);
            Assert.True(Guid.TryParse(d.EventId, out _));
        });
        Assert.Equal(payment.CreatedAt, deliveries.Single(d => d.Type == PaymentEvents.Authorized).OccurredAt);
        Assert.Equal(api.Clock.GetUtcNow(), deliveries.Single(d => d.Type == PaymentEvents.Captured).OccurredAt);

        // Delivered events are not sent again.
        await api.Dispatcher.DispatchDueAsync(Ct);
        Assert.Equal(2, api.Receiver.For(payment.Id).Count);
        Assert.All(await api.Dispatcher.ListForPaymentAsync(payment.Id, Ct), e => Assert.NotNull(e.DeliveredAt));
    }

    [Fact]
    public async Task The_scheduled_background_pass_expires_overdue_payments_and_delivers_their_events()
    {
        var payment = await api.CreateAsync(api.NextTerminal(), "99.00");
        api.Clock.Advance(TimeSpan.FromSeconds(ApiFixture.LifetimeSeconds + 1));

        await BackgroundPass.RunAsync(api.Factory.Services, Ct);

        var read = (await api.Cashier().GetFromJsonAsync<PaymentResponse>($"/api/payments/{payment.Id}", Ct))!;
        Assert.Equal("Expired", read.Status);
        Assert.Equal([PaymentEvents.Authorized, PaymentEvents.Failed], api.Receiver.For(payment.Id).Select(d => d.Type).Order());
    }

    [Fact]
    public async Task Expired_and_cancelled_payments_are_reported_as_failed()
    {
        var expired = await api.CreateAsync(api.NextTerminal());
        var cancelled = await api.CreateAsync(api.NextTerminal());
        using var cancel = await api.Cashier().PostAsync($"/api/payments/{cancelled.Id}/cancel", null, Ct);
        api.Clock.Advance(TimeSpan.FromSeconds(ApiFixture.LifetimeSeconds + 1));
        await api.Repository.ExpireOverdueAsync(api.Clock.GetUtcNow(), Ct);

        await api.Dispatcher.DispatchDueAsync(Ct);

        var expiredEvent = Assert.Single(api.Receiver.For(expired.Id), d => d.Type == PaymentEvents.Failed);
        Assert.Equal(expired.ExpiresAt, expiredEvent.OccurredAt);      // when it expired, not when the sweep ran
        Assert.Single(api.Receiver.For(cancelled.Id), d => d.Type == PaymentEvents.Failed);
    }

    [Fact]
    public async Task A_refused_state_change_writes_no_event()
    {
        var payment = await api.CreateAsync(api.NextTerminal());
        await PayAsync(payment);
        var customer = api.Anonymous();
        using var again = await customer.PostAsync($"/api/pay/{ApiFixture.TokenOf(payment)}/confirm", null, Ct);
        using var cancel = await api.Cashier().PostAsync($"/api/payments/{payment.Id}/cancel", null, Ct);
        Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, cancel.StatusCode);

        var events = await api.Dispatcher.ListForPaymentAsync(payment.Id, Ct);

        Assert.Equal([PaymentEvents.Authorized, PaymentEvents.Captured], events.Select(e => e.EventType).Order());
    }

    [Fact]
    public async Task A_failed_delivery_is_retried_after_a_delay_with_the_same_event_id()
    {
        var payment = await api.CreateAsync(api.NextTerminal());
        api.Receiver.RespondWith[payment.Id.ToString()] = HttpStatusCode.ServiceUnavailable;

        await api.Dispatcher.DispatchDueAsync(Ct);
        var first = Assert.Single(api.Receiver.For(payment.Id));

        // Not again before the backoff has passed, even if the receiver has recovered.
        api.Receiver.RespondWith.Clear();
        api.Clock.Advance(TimeSpan.FromSeconds(4));
        await api.Dispatcher.DispatchDueAsync(Ct);
        Assert.Single(api.Receiver.For(payment.Id));

        api.Clock.Advance(TimeSpan.FromSeconds(2));
        await api.Dispatcher.DispatchDueAsync(Ct);
        var deliveries = api.Receiver.For(payment.Id);
        Assert.Equal(2, deliveries.Count);
        Assert.Equal(first.EventId, deliveries[1].EventId);     // the receiver deduplicates on this

        var stored = Assert.Single(await api.Dispatcher.ListForPaymentAsync(payment.Id, Ct));
        Assert.NotNull(stored.DeliveredAt);
        Assert.Equal(2, stored.Attempts);
        Assert.Null(stored.LastError);
    }

    [Fact]
    public async Task An_unreachable_receiver_is_retried_until_the_attempts_run_out()
    {
        var payment = await api.CreateAsync(api.NextTerminal());
        api.Receiver.Unreachable[payment.Id.ToString()] = true;

        for (var attempt = 1; attempt <= ApiFixture.WebhookMaxAttempts + 2; attempt++)
        {
            await api.Dispatcher.DispatchDueAsync(Ct);
            api.Clock.Advance(TimeSpan.FromMinutes(11));        // longer than the longest backoff
        }

        var stored = Assert.Single(await api.Dispatcher.ListForPaymentAsync(payment.Id, Ct));
        Assert.Equal(ApiFixture.WebhookMaxAttempts, stored.Attempts);
        Assert.NotNull(stored.FailedAt);                        // kept for inspection, not deleted
        Assert.Null(stored.DeliveredAt);
        Assert.Equal("connection refused", stored.LastError);
    }

    [Fact]
    public async Task A_delivery_the_receiver_rejects_outright_is_not_retried()
    {
        var payment = await api.CreateAsync(api.NextTerminal());
        api.Receiver.RespondWith[payment.Id.ToString()] = HttpStatusCode.Unauthorized;

        await api.Dispatcher.DispatchDueAsync(Ct);
        api.Clock.Advance(TimeSpan.FromMinutes(11));
        await api.Dispatcher.DispatchDueAsync(Ct);

        Assert.Single(api.Receiver.For(payment.Id));
        var stored = Assert.Single(await api.Dispatcher.ListForPaymentAsync(payment.Id, Ct));
        Assert.NotNull(stored.FailedAt);
        Assert.Equal("HTTP 401", stored.LastError);
    }

    [Fact]
    public async Task Dispatchers_running_side_by_side_send_each_event_once()
    {
        var payments = new List<PaymentResponse>();
        for (var i = 0; i < 6; i++)
        {
            payments.Add(await api.CreateAsync(api.NextTerminal()));
        }

        await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => api.Dispatcher.DispatchDueAsync(Ct)));

        foreach (var payment in payments)
        {
            Assert.Single(api.Receiver.For(payment.Id));
        }
    }

    [Theory]
    [InlineData(1, 5)]
    [InlineData(2, 10)]
    [InlineData(4, 40)]
    [InlineData(8, 600)]
    [InlineData(30, 600)]
    public void Backoff_doubles_and_is_capped(int attempts, int expectedSeconds)
    {
        Assert.Equal(TimeSpan.FromSeconds(expectedSeconds), WebhookDispatcher.Backoff(attempts));
    }
}

public sealed class WebhookSignatureTests
{
    [Fact]
    public void Known_value_matches_an_independent_implementation()
    {
        // Computed with Python's hmac module, not with this code. The receiver project signs the same way.
        var signature = WebhookSignature.Compute("unit-test-webhook-secret", "1794571200", """{"eventId":"e1"}"""u8);

        Assert.Equal("sha256=ec64af80f1a01e15c52820a54b984a57e687b3987c6011b8ff28c92df282d3e9", signature);
    }

    [Fact]
    public void Body_follows_the_receivers_contract()
    {
        var body = new PaymentEventBody(
            "evt-1", PaymentEvents.Captured, "pay-1", 45000, "RSD", new DateTimeOffset(2026, 11, 13, 12, 0, 0, TimeSpan.Zero));

        Assert.Equal(
            """{"eventId":"evt-1","type":"payment.captured","paymentId":"pay-1","amount":45000,"currency":"RSD","occurredAt":"2026-11-13T12:00:00+00:00"}""",
            System.Text.Encoding.UTF8.GetString(body.ToJson()));
    }
}
