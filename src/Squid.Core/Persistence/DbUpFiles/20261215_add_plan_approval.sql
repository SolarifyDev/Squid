-- One row per plan token whose apply was refused for want of a person's confirmation: written pending (with the summary the server built),
-- then approved or rejected by the person the plan was previewed under (only an interactive session may decide), then consumed by the one
-- apply that takes the plan on it. plan_id is the token's id. status: 1 pending, 2 approved, 3 rejected, 4 consumed. api_key_id is 0 when
-- the plan was previewed without a key. No foreign keys: deleting a user, a key or a space must never be blocked by, or cascade into, these
-- short-lived rows. Rows are purged once their token expired longer ago than the idempotency retention.
CREATE TABLE IF NOT EXISTS plan_approval (
    id                bigserial    PRIMARY KEY,
    plan_id           text         NOT NULL,
    user_id           integer      NOT NULL,
    api_key_id        integer      NOT NULL DEFAULT 0,
    space_id          integer      NOT NULL,
    request_hash      char(64)     NOT NULL,
    state_fingerprint text         NOT NULL,
    confirmation_json jsonb        NOT NULL,
    status            smallint     NOT NULL,
    expires_at        timestamptz  NOT NULL,
    decided_by        integer      NULL,
    decided_at        timestamptz  NULL,
    consumed_at       timestamptz  NULL,
    created_date      timestamptz  NOT NULL DEFAULT now(),
    CONSTRAINT ux_plan_approval_plan_id UNIQUE (plan_id)
);

CREATE INDEX IF NOT EXISTS ix_plan_approval_pending ON plan_approval (user_id, space_id, created_date) WHERE status = 1;

CREATE INDEX IF NOT EXISTS ix_plan_approval_expires_at ON plan_approval (expires_at);
