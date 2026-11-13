using System.Globalization;
using System.Net;
using Dapper;
using Microsoft.Extensions.Options;
using Npgsql;
using QrPos.Core;

namespace QrPos.Api;

public sealed class WebhookOptions
{
    /// <summary>Where events are posted. Empty turns delivery off; events still collect in the outbox.</summary>
    public string Url { get; set; } = "";

    /// <summary>Shared with the receiver; signs every delivery.</summary>
    public string SigningSecret { get; set; } = "";

    /// <summary>How often the outbox is checked. Zero turns the background loop off.</summary>
    public int PollSeconds { get; set; } = 2;

    /// <summary>After this many failed deliveries an event is given up on and kept for inspection.</summary>
    public int MaxAttempts { get; set; } = 8;

    public int BatchSize { get; set; } = 20;

    /// <summary>How long a claimed event stays invisible to other dispatchers. Must exceed the HTTP timeout.</summary>
    public int LeaseSeconds { get; set; } = 30;
}

public sealed record OutboxEvent(
    Guid Id,
    Guid PaymentId,
    string EventType,
    long AmountMinor,
    string Currency,
    DateTimeOffset OccurredAt,
    int Attempts,
    DateTimeOffset? DeliveredAt,
    DateTimeOffset? FailedAt,
    string? LastError);

/// <summary>
/// Sends outbox events to the merchant's webhook, at least once.
///
/// "At least once" is deliberate. The dispatcher can crash after the receiver accepted an event but
/// before that was recorded, and then the event goes out again. The event id never changes between
/// attempts, and the receiver ignores an id it has already processed.
///
/// Events of one payment may arrive out of order (an early one can be retried after a later one got
/// through). The receiver is built for that: its payment status only ever moves forward.
/// </summary>
public sealed class WebhookDispatcher(
    NpgsqlDataSource dataSource,
    IHttpClientFactory httpClientFactory,
    IOptions<WebhookOptions> options,
    TimeProvider clock,
    ILogger<WebhookDispatcher> logger) : BackgroundService
{
    public const string HttpClientName = "webhooks";

    private const string Columns = """
        id AS Id, payment_id AS PaymentId, event_type AS EventType, amount_minor AS AmountMinor,
        currency AS Currency, occurred_at AS OccurredAt, attempts AS Attempts,
        delivered_at AS DeliveredAt, failed_at AS FailedAt, last_error AS LastError
        """;

    private readonly WebhookOptions _options = options.Value;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (_options.PollSeconds <= 0 || string.IsNullOrEmpty(_options.Url))
        {
            return;
        }

        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(_options.PollSeconds));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await DispatchDueAsync(stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Webhook dispatch failed");
            }
        }
    }

    /// <summary>Sends every event that is due now. Returns how many were delivered.</summary>
    public async Task<int> DispatchDueAsync(CancellationToken cancellationToken)
    {
        var delivered = 0;
        foreach (var claimed in await ClaimDueAsync(cancellationToken))
        {
            var error = await SendAsync(claimed, cancellationToken);
            var now = clock.GetUtcNow();
            if (error is null)
            {
                await ExecuteAsync("UPDATE outbox_events SET delivered_at = @now, last_error = NULL WHERE id = @Id",
                    new { claimed.Id, now }, cancellationToken);
                delivered++;
            }
            else if (error.Permanent || claimed.Attempts >= _options.MaxAttempts)
            {
                await ExecuteAsync("UPDATE outbox_events SET failed_at = @now, last_error = @message WHERE id = @Id",
                    new { claimed.Id, now, message = error.Message }, cancellationToken);
                logger.LogError("Gave up on event {EventId} after {Attempts} attempt(s): {Error}",
                    claimed.Id, claimed.Attempts, error.Message);
            }
            else
            {
                await ExecuteAsync("UPDATE outbox_events SET next_attempt_at = @next, last_error = @message WHERE id = @Id",
                    new { claimed.Id, next = now + Backoff(claimed.Attempts), message = error.Message }, cancellationToken);
                logger.LogWarning("Event {EventId} attempt {Attempts} failed, will retry: {Error}",
                    claimed.Id, claimed.Attempts, error.Message);
            }
        }

        return delivered;
    }

    /// <summary>5 s, 10 s, 20 s ... capped at 10 minutes.</summary>
    public static TimeSpan Backoff(int attempts) =>
        TimeSpan.FromSeconds(Math.Min(600, 5 * Math.Pow(2, Math.Max(0, attempts - 1))));

    public async Task<IReadOnlyList<OutboxEvent>> ListForPaymentAsync(Guid paymentId, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        var rows = await connection.QueryAsync<OutboxRow>(new CommandDefinition(
            $"SELECT {Columns} FROM outbox_events WHERE payment_id = @paymentId ORDER BY created_at, id",
            new { paymentId },
            cancellationToken: cancellationToken));
        return rows.Select(row => row.ToEvent()).ToList();
    }

    /// <summary>
    /// Takes a batch of due events for this dispatcher by pushing their next attempt a lease into the
    /// future. SKIP LOCKED lets several API instances dispatch side by side without taking the same
    /// rows, and no transaction stays open while the HTTP calls run. If this process dies mid-send,
    /// the lease runs out and the events become due again.
    /// </summary>
    private async Task<IReadOnlyList<OutboxEvent>> ClaimDueAsync(CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        var rows = await connection.QueryAsync<OutboxRow>(new CommandDefinition(
            $"""
            UPDATE outbox_events SET attempts = attempts + 1, next_attempt_at = @leaseUntil
            WHERE id IN (
                SELECT id FROM outbox_events
                WHERE delivered_at IS NULL AND failed_at IS NULL AND next_attempt_at <= @now
                ORDER BY created_at
                LIMIT @batch
                FOR UPDATE SKIP LOCKED)
            RETURNING {Columns}
            """,
            new { now, leaseUntil = now.AddSeconds(_options.LeaseSeconds), batch = _options.BatchSize },
            cancellationToken: cancellationToken));
        return rows.Select(row => row.ToEvent()).OrderBy(e => e.Id).ToList();
    }

    private async Task<DeliveryError?> SendAsync(OutboxEvent outboxEvent, CancellationToken cancellationToken)
    {
        var body = new PaymentEventBody(
            outboxEvent.Id.ToString(),
            outboxEvent.EventType,
            outboxEvent.PaymentId.ToString(),
            outboxEvent.AmountMinor,
            outboxEvent.Currency,
            outboxEvent.OccurredAt).ToJson();
        var timestamp = clock.GetUtcNow().ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);

        using var request = new HttpRequestMessage(HttpMethod.Post, _options.Url);
        request.Content = new ByteArrayContent(body);
        request.Content.Headers.ContentType = new("application/json");
        request.Headers.Add(WebhookSignature.TimestampHeader, timestamp);
        request.Headers.Add(WebhookSignature.SignatureHeader, WebhookSignature.Compute(_options.SigningSecret, timestamp, body));

        try
        {
            using var response = await httpClientFactory.CreateClient(HttpClientName).SendAsync(request, cancellationToken);
            if (response.IsSuccessStatusCode)
            {
                return null;
            }

            // The receiver refusing the event itself (bad signature, bad payload) will not change on
            // a retry. Being busy or briefly broken will.
            var retryable = (int)response.StatusCode >= 500
                || response.StatusCode is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests;
            return new DeliveryError($"HTTP {(int)response.StatusCode}", Permanent: !retryable);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return new DeliveryError(ex.Message, Permanent: false);
        }
    }

    private async Task ExecuteAsync(string sql, object parameters, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await connection.ExecuteAsync(new CommandDefinition(sql, parameters, cancellationToken: cancellationToken));
    }

    private sealed record DeliveryError(string Message, bool Permanent);

    internal sealed class OutboxRow
    {
        public Guid Id { get; set; }
        public Guid PaymentId { get; set; }
        public string EventType { get; set; } = "";
        public long AmountMinor { get; set; }
        public string Currency { get; set; } = "";
        public DateTime OccurredAt { get; set; }
        public int Attempts { get; set; }
        public DateTime? DeliveredAt { get; set; }
        public DateTime? FailedAt { get; set; }
        public string? LastError { get; set; }

        public OutboxEvent ToEvent() => new(
            Id, PaymentId, EventType, AmountMinor, Currency, Utc(OccurredAt), Attempts,
            DeliveredAt is { } d ? Utc(d) : null, FailedAt is { } f ? Utc(f) : null, LastError);

        private static DateTimeOffset Utc(DateTime value) => new(DateTime.SpecifyKind(value, DateTimeKind.Utc));
    }
}
