-- Events waiting to be sent to the merchant's webhook (transactional outbox).
--
-- A row is written by the same statement that changes the payment, so the two cannot disagree:
-- there is never a paid payment without its event, and never an event for a change that was
-- rolled back. A background dispatcher sends the rows afterwards and retries until it succeeds.
CREATE TABLE outbox_events (
    id              uuid        PRIMARY KEY,           -- also the eventId the receiver deduplicates on
    payment_id      uuid        NOT NULL REFERENCES payments (id),
    event_type      text        NOT NULL CHECK (event_type IN ('payment.authorized', 'payment.captured', 'payment.failed')),
    amount_minor    bigint      NOT NULL,
    currency        char(3)     NOT NULL,
    occurred_at     timestamptz NOT NULL,
    created_at      timestamptz NOT NULL,
    next_attempt_at timestamptz NOT NULL,              -- also the lease: a claimed row is pushed into the future
    attempts        integer     NOT NULL DEFAULT 0,
    delivered_at    timestamptz NULL,
    failed_at       timestamptz NULL,                  -- gave up: too many attempts or a permanent refusal
    last_error      text        NULL
);

-- The dispatcher looks only at rows that still need sending.
CREATE INDEX ix_outbox_due ON outbox_events (next_attempt_at) WHERE delivered_at IS NULL AND failed_at IS NULL;

CREATE INDEX ix_outbox_payment ON outbox_events (payment_id);
