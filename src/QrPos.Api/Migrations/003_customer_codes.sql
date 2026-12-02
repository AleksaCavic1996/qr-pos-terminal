-- Customer-presented codes: the customer shows a one-time QR code to the terminal's camera.
--
-- A row is written by the same statement that marks the payment paid, and only for a payment
-- that really changed. The primary key is what makes a code single-use: the statement does not
-- pay with a code that already has a row, and if two uses race, the second insert fails and its
-- whole statement, payment included, is rolled back.
CREATE TABLE customer_codes (
    code_id     uuid        PRIMARY KEY,
    payment_id  uuid        NOT NULL UNIQUE REFERENCES payments (id),
    used_at     timestamptz NOT NULL
);

-- How a paid payment was paid: 'link' (the customer scanned the terminal) or 'code' (the
-- terminal scanned the customer). Null for payments that are not paid, and for older rows.
ALTER TABLE payments ADD COLUMN paid_with text CHECK (paid_with IN ('link', 'code'));
