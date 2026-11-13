using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Options;
using QrPos.Core;

namespace QrPos.Api;

public enum TransitionOutcome
{
    Done,
    NotFound,

    /// <summary>The payment was not pending any more; <see cref="TransitionResult.Payment"/> shows what it is now.</summary>
    Rejected,
}

public sealed record TransitionResult(TransitionOutcome Outcome, Payment? Payment);

public sealed class PaymentService(
    PaymentRepository repository,
    IOptions<PaymentOptions> options,
    TimeProvider clock)
{
    // No 0/O or 1/I/L: the cashier and the customer compare this code by eye.
    private const string ReferenceAlphabet = "ABCDEFGHJKMNPQRSTUVWXYZ23456789";

    private readonly PaymentOptions _options = options.Value;

    public DateTimeOffset Now => clock.GetUtcNow();

    public Task<CreateResult> CreateAsync(
        string terminalId,
        long amountMinor,
        string currency,
        string idempotencyKey,
        CancellationToken cancellationToken)
    {
        var now = Now;
        var payment = new Payment(
            Guid.CreateVersion7(now),
            terminalId,
            amountMinor,
            currency,
            PaymentStatus.Pending,
            RandomNumberGenerator.GetString(ReferenceAlphabet, 6),
            now,
            now.AddSeconds(_options.LifetimeSeconds),
            CompletedAt: null,
            CancelledBy: null);

        // What "the same request" means for a repeated idempotency key.
        var requestHash = Convert.ToHexStringLower(
            SHA256.HashData(Encoding.UTF8.GetBytes($"{terminalId}|{amountMinor}|{currency}")));

        return repository.CreateAsync(payment, idempotencyKey, requestHash, cancellationToken);
    }

    public Task<Payment?> GetAsync(Guid id, CancellationToken cancellationToken) =>
        repository.GetAsync(id, cancellationToken);

    public Task<IReadOnlyList<Payment>> ListRecentAsync(string? terminalId, int limit, CancellationToken cancellationToken) =>
        repository.ListRecentAsync(terminalId, Math.Clamp(limit, 1, 100), cancellationToken);

    public Task<Payment?> GetLatestForTerminalAsync(string terminalId, CancellationToken cancellationToken) =>
        repository.GetLatestForTerminalAsync(terminalId, cancellationToken);

    public async Task<TransitionResult> ConfirmAsync(Guid id, CancellationToken cancellationToken)
    {
        var paid = await repository.MarkPaidAsync(id, Now, cancellationToken);
        return paid is not null
            ? new TransitionResult(TransitionOutcome.Done, paid)
            : await ExplainAsync(id, terminalId: null, cancellationToken);
    }

    public async Task<TransitionResult> CancelAsync(
        Guid id,
        string cancelledBy,
        string? terminalId,
        CancellationToken cancellationToken)
    {
        var cancelled = await repository.MarkCancelledAsync(id, cancelledBy, terminalId, Now, cancellationToken);
        return cancelled is not null
            ? new TransitionResult(TransitionOutcome.Done, cancelled)
            : await ExplainAsync(id, terminalId, cancellationToken);
    }

    public string PayUrl(Payment payment) =>
        _options.PayUrlBase + PaymentToken.Create(payment.Id, payment.ExpiresAt, _options.TokenSecret);

    public bool TryReadToken(string token, out Guid paymentId) =>
        PaymentToken.TryParse(token, _options.TokenSecret, out paymentId, out _);

    /// <summary>The update changed nothing; find out whether the payment is missing or simply finished.</summary>
    private async Task<TransitionResult> ExplainAsync(Guid id, string? terminalId, CancellationToken cancellationToken)
    {
        var current = await repository.GetAsync(id, cancellationToken);
        return current is null || (terminalId is not null && current.TerminalId != terminalId)
            ? new TransitionResult(TransitionOutcome.NotFound, null)
            : new TransitionResult(TransitionOutcome.Rejected, current);
    }
}
