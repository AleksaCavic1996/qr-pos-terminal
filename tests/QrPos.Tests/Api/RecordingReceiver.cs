using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using QrPos.Core;

namespace QrPos.Tests.Api;

public sealed record Delivery(
    string EventId,
    string Type,
    string PaymentId,
    long Amount,
    string Currency,
    DateTimeOffset OccurredAt,
    bool SignatureValid,
    string? ContentType);

/// <summary>
/// Stands in for the merchant's webhook endpoint: records every delivery, checks its signature the
/// way the real receiver does, and answers per payment so a test can make "its" events fail while
/// events left over from other tests are simply accepted.
/// </summary>
public sealed class RecordingReceiver(string secret) : HttpMessageHandler
{
    public ConcurrentQueue<Delivery> Deliveries { get; } = new();

    /// <summary>Payment id to the status its events get. Anything else gets 202.</summary>
    public ConcurrentDictionary<string, HttpStatusCode> RespondWith { get; } = new();

    /// <summary>Payment ids whose deliveries fail at the network level.</summary>
    public ConcurrentDictionary<string, bool> Unreachable { get; } = new();

    public IReadOnlyList<Delivery> For(Guid paymentId) =>
        Deliveries.Where(d => d.PaymentId == paymentId.ToString()).ToList();

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = await request.Content!.ReadAsByteArrayAsync(cancellationToken);
        var json = JsonDocument.Parse(body).RootElement;
        var paymentId = json.GetProperty("paymentId").GetString()!;

        if (Unreachable.ContainsKey(paymentId))
        {
            throw new HttpRequestException("connection refused");
        }

        var timestamp = request.Headers.GetValues(WebhookSignature.TimestampHeader).Single();
        var signature = request.Headers.GetValues(WebhookSignature.SignatureHeader).Single();
        Deliveries.Enqueue(new Delivery(
            json.GetProperty("eventId").GetString()!,
            json.GetProperty("type").GetString()!,
            paymentId,
            json.GetProperty("amount").GetInt64(),
            json.GetProperty("currency").GetString()!,
            json.GetProperty("occurredAt").GetDateTimeOffset(),
            signature == WebhookSignature.Compute(secret, timestamp, body),
            request.Content.Headers.ContentType?.MediaType));

        return new HttpResponseMessage(RespondWith.GetValueOrDefault(paymentId, HttpStatusCode.Accepted));
    }
}
