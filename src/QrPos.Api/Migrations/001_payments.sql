CREATE TABLE payments (
    id              uuid        PRIMARY KEY,
    terminal_id     text        NOT NULL,
    amount_minor    bigint      NOT NULL CHECK (amount_minor > 0),
    currency        char(3)     NOT NULL,
    status          text        NOT NULL CHECK (status IN ('Pending', 'Paid', 'Expired', 'Cancelled')),
    reference       text        NOT NULL,
    idempotency_key text        NOT NULL,
    request_hash    text        NOT NULL,
    created_at      timestamptz NOT NULL,
    expires_at      timestamptz NOT NULL,
    completed_at    timestamptz NULL,
    cancelled_by    text        NULL,

    -- A repeated create request (same key) finds the first payment instead of making a second one.
    CONSTRAINT uq_payments_idempotency UNIQUE (terminal_id, idempotency_key),
    CONSTRAINT ck_payments_completed CHECK ((status = 'Pending') = (completed_at IS NULL))
);

-- A terminal has one screen, so it can show one payment at a time. The database enforces it,
-- which also covers two cashiers creating a payment for the same terminal at the same moment.
CREATE UNIQUE INDEX ux_payments_one_pending_per_terminal ON payments (terminal_id) WHERE status = 'Pending';

-- The expiry sweep looks only at pending payments.
CREATE INDEX ix_payments_pending_expiry ON payments (expires_at) WHERE status = 'Pending';

-- "What should this terminal show now" reads the newest payment of a terminal.
CREATE INDEX ix_payments_terminal_created ON payments (terminal_id, created_at DESC);
