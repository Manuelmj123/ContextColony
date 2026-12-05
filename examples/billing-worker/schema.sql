CREATE TABLE IF NOT EXISTS invoices (
    id           BIGSERIAL PRIMARY KEY,
    order_id     UUID        NOT NULL UNIQUE,
    customer_id  TEXT        NOT NULL,
    currency     CHAR(3)     NOT NULL,
    net_minor    BIGINT      NOT NULL,
    vat_minor    BIGINT      NOT NULL,
    gross_minor  BIGINT      NOT NULL,
    issued_at    TIMESTAMPTZ NOT NULL DEFAULT now()
);

CREATE INDEX IF NOT EXISTS ix_invoices_customer_id ON invoices (customer_id);
