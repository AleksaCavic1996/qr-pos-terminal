using Dapper;
using Npgsql;
using QrPos.Core;

namespace QrPos.Api;

public enum CreateOutcome
{
    Created,

    /// <summary>The same request was already accepted; this is that payment.</summary>
    Replayed,

    /// <summary>The idempotency key was used before with a different amount or currency.</summary>
    KeyReused,

    /// <summary>The terminal is still showing another pending payment.</summary>
    TerminalBusy,
}

public sealed record CreateResult(CreateOutcome Outcome, Payment? Payment);

/// <summary>
/// All state changes are single statements whose WHERE clause states the precondition
/// ("still pending and not past the deadline"). Two requests racing for the same payment cannot both
/// succeed: the database lets one statement change the row and the other finds nothing to update.
///
/// The same statement also writes the webhook event to the outbox (see 002_outbox.sql), so a state
/// change and its event are stored together or not at all.
///
/// The current time always comes from the caller, never from the database clock, so tests control it.
/// </summary>
public sealed class PaymentRepository(NpgsqlDataSource dataSource)
{
    private const string OnePendingPerTerminalIndex = "ux_payments_one_pending_per_terminal";

    private const string Columns = """
        id AS Id, terminal_id AS TerminalId, amount_minor AS AmountMinor, currency AS Currency,
        status AS Status, reference AS Reference, created_at AS CreatedAt, expires_at AS ExpiresAt,
        completed_at AS CompletedAt, cancelled_by AS CancelledBy, request_hash AS RequestHash,
        paid_with AS PaidWith
        """;

    private const string ExpireWhere = "status = 'Pending' AND expires_at <= @now";

    public async Task<CreateResult> CreateAsync(
        Payment payment,
        string idempotencyKey,
        string requestHash,
        CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        // An overdue payment the sweep has not reached yet must not keep the terminal busy.
        await connection.ExecuteAsync(new CommandDefinition(
            ChangeWithEvent(
                $"UPDATE payments SET status = 'Expired', completed_at = expires_at WHERE terminal_id = @TerminalId AND {ExpireWhere}",
                PaymentEvents.Failed,
                occurredAt: "expires_at",
                select: "count(*)"),
            new { payment.TerminalId, now = payment.CreatedAt },
            transaction,
            cancellationToken: cancellationToken));

        int inserted;
        try
        {
            inserted = await connection.ExecuteScalarAsync<int>(new CommandDefinition(
                ChangeWithEvent(
                    """
                    INSERT INTO payments (id, terminal_id, amount_minor, currency, status, reference,
                                          idempotency_key, request_hash, created_at, expires_at)
                    VALUES (@Id, @TerminalId, @AmountMinor, @Currency, 'Pending', @Reference,
                            @idempotencyKey, @requestHash, @now, @ExpiresAt)
                    ON CONFLICT (terminal_id, idempotency_key) DO NOTHING
                    """,
                    PaymentEvents.Authorized,
                    occurredAt: "created_at",
                    select: "count(*)"),
                new
                {
                    payment.Id,
                    payment.TerminalId,
                    payment.AmountMinor,
                    payment.Currency,
                    payment.Reference,
                    idempotencyKey,
                    requestHash,
                    now = payment.CreatedAt,
                    payment.ExpiresAt,
                },
                transaction,
                cancellationToken: cancellationToken));
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation
                                           && ex.ConstraintName == OnePendingPerTerminalIndex)
        {
            await transaction.RollbackAsync(cancellationToken);
            return new CreateResult(CreateOutcome.TerminalBusy, null);
        }

        if (inserted == 1)
        {
            await transaction.CommitAsync(cancellationToken);
            return new CreateResult(CreateOutcome.Created, payment);
        }

        var existing = await connection.QuerySingleAsync<PaymentRow>(new CommandDefinition(
            $"SELECT {Columns} FROM payments WHERE terminal_id = @TerminalId AND idempotency_key = @idempotencyKey",
            new { payment.TerminalId, idempotencyKey },
            transaction,
            cancellationToken: cancellationToken));
        await transaction.CommitAsync(cancellationToken);

        return existing.RequestHash == requestHash
            ? new CreateResult(CreateOutcome.Replayed, existing.ToPayment())
            : new CreateResult(CreateOutcome.KeyReused, null);
    }

    public Task<Payment?> GetAsync(Guid id, CancellationToken cancellationToken) =>
        QueryAsync($"SELECT {Columns} FROM payments WHERE id = @id", new { id }, cancellationToken);

    public Task<Payment?> GetLatestForTerminalAsync(string terminalId, CancellationToken cancellationToken) =>
        QueryAsync(
            $"SELECT {Columns} FROM payments WHERE terminal_id = @terminalId ORDER BY created_at DESC LIMIT 1",
            new { terminalId },
            cancellationToken);

    /// <summary>The newest payments first, optionally for one terminal.</summary>
    public async Task<IReadOnlyList<Payment>> ListRecentAsync(string? terminalId, int limit, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        var rows = await connection.QueryAsync<PaymentRow>(new CommandDefinition(
            $"""
            SELECT {Columns} FROM payments
            WHERE @terminalId::text IS NULL OR terminal_id = @terminalId
            ORDER BY created_at DESC LIMIT @limit
            """,
            new { terminalId, limit },
            cancellationToken: cancellationToken));
        return rows.Select(row => row.ToPayment()).ToList();
    }

    /// <summary>Pending to Paid. Returns null when the payment is not pending any more or is past its deadline.</summary>
    public Task<Payment?> MarkPaidAsync(Guid id, DateTimeOffset now, CancellationToken cancellationToken) =>
        QueryAsync(
            ChangeWithEvent(
                "UPDATE payments SET status = 'Paid', completed_at = @now, paid_with = 'link' WHERE id = @id AND status = 'Pending' AND expires_at > @now",
                PaymentEvents.Captured,
                occurredAt: "completed_at",
                select: Columns),
            new { id, now },
            cancellationToken);

    /// <summary>
    /// Pending to Paid with a customer code, for this terminal's payment only. One statement pays and
    /// records the code: the code is written only for a payment that really changed, and its primary
    /// key lets only one payment ever use it. Returns null when nothing changed. Two uses of the same
    /// code at the same moment end in a unique violation for the second, which the caller reports as
    /// a used code.
    /// </summary>
    public Task<Payment?> MarkPaidWithCodeAsync(
        Guid id,
        string terminalId,
        Guid codeId,
        DateTimeOffset now,
        CancellationToken cancellationToken) =>
        QueryAsync(
            ChangeWithEvent(
                """
                UPDATE payments SET status = 'Paid', completed_at = @now, paid_with = 'code'
                WHERE id = @id AND terminal_id = @terminalId AND status = 'Pending' AND expires_at > @now
                  AND NOT EXISTS (SELECT 1 FROM customer_codes WHERE code_id = @codeId)
                """,
                PaymentEvents.Captured,
                occurredAt: "completed_at",
                select: Columns,
                after: "used AS (INSERT INTO customer_codes (code_id, payment_id, used_at) SELECT @codeId, id, @now FROM changed)"),
            new { id, terminalId, codeId, now },
            cancellationToken);

    /// <summary>The payment a customer code was used for, or null when it has not been used.</summary>
    public async Task<Payment?> GetPaidWithCodeAsync(Guid codeId, CancellationToken cancellationToken) =>
        await QueryAsync(
            $"SELECT {Columns} FROM payments WHERE id = (SELECT payment_id FROM customer_codes WHERE code_id = @codeId)",
            new { codeId },
            cancellationToken);

    /// <summary>Pending to Cancelled. With a terminal id, only that terminal's own payment is touched.</summary>
    public Task<Payment?> MarkCancelledAsync(
        Guid id,
        string cancelledBy,
        string? terminalId,
        DateTimeOffset now,
        CancellationToken cancellationToken) =>
        QueryAsync(
            ChangeWithEvent(
                """
                UPDATE payments SET status = 'Cancelled', completed_at = @now, cancelled_by = @cancelledBy
                WHERE id = @id AND status = 'Pending' AND expires_at > @now
                  AND (@terminalId::text IS NULL OR terminal_id = @terminalId)
                """,
                PaymentEvents.Failed,
                occurredAt: "completed_at",
                select: Columns),
            new { id, cancelledBy, terminalId, now },
            cancellationToken);

    /// <summary>Marks every overdue pending payment as expired and returns how many there were.</summary>
    public async Task<int> ExpireOverdueAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        return await connection.ExecuteScalarAsync<int>(new CommandDefinition(
            ChangeWithEvent(
                $"UPDATE payments SET status = 'Expired', completed_at = expires_at WHERE {ExpireWhere}",
                PaymentEvents.Failed,
                occurredAt: "expires_at",
                select: "count(*)"),
            new { now },
            cancellationToken: cancellationToken));
    }

    /// <summary>
    /// Wraps a change to payments so that one statement changes the rows, writes one outbox event per
    /// changed row and returns the result. PostgreSQL runs both data-modifying parts atomically.
    /// Needs the @now parameter.
    /// </summary>
    private static string ChangeWithEvent(
        string change, string eventType, string occurredAt, string select, string? after = null) => $"""
        WITH changed AS (
            {change}
            RETURNING *
        ), logged AS (
            INSERT INTO outbox_events (id, payment_id, event_type, amount_minor, currency, occurred_at, created_at, next_attempt_at)
            SELECT uuidv7(), id, '{eventType}', amount_minor, currency, {occurredAt}, @now, @now FROM changed
        ){(after is null ? "" : ", " + after)}
        SELECT {select} FROM changed
        """;

    private async Task<Payment?> QueryAsync(string sql, object parameters, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        var row = await connection.QuerySingleOrDefaultAsync<PaymentRow>(
            new CommandDefinition(sql, parameters, cancellationToken: cancellationToken));
        return row?.ToPayment();
    }

    /// <summary>The row as Npgsql returns it: timestamptz comes back as a UTC DateTime.</summary>
    internal sealed class PaymentRow
    {
        public Guid Id { get; set; }
        public string TerminalId { get; set; } = "";
        public long AmountMinor { get; set; }
        public string Currency { get; set; } = "";
        public string Status { get; set; } = "";
        public string Reference { get; set; } = "";
        public DateTime CreatedAt { get; set; }
        public DateTime ExpiresAt { get; set; }
        public DateTime? CompletedAt { get; set; }
        public string? CancelledBy { get; set; }
        public string RequestHash { get; set; } = "";
        public string? PaidWith { get; set; }

        public Payment ToPayment() => new(
            Id,
            TerminalId,
            AmountMinor,
            Currency,
            Enum.Parse<PaymentStatus>(Status),
            Reference,
            new DateTimeOffset(DateTime.SpecifyKind(CreatedAt, DateTimeKind.Utc)),
            new DateTimeOffset(DateTime.SpecifyKind(ExpiresAt, DateTimeKind.Utc)),
            CompletedAt is { } completed ? new DateTimeOffset(DateTime.SpecifyKind(completed, DateTimeKind.Utc)) : null,
            CancelledBy,
            PaidWith);
    }
}
