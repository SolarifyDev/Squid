-- One row per Idempotency-Key a caller sent with a command: held while the command runs, then the response it answered, replayed to a retry
-- with the same key. The key is scoped by caller (user and API key, 0 for a session), space (0 for none) and message type. No foreign keys:
-- deleting a user or a key must never be blocked by, or cascade into, these short-lived rows. Rows older than the retention period are purged.
CREATE TABLE IF NOT EXISTS idempotency_record (
    id               bigserial    PRIMARY KEY,
    user_id          integer      NOT NULL,
    api_key_id       integer      NOT NULL DEFAULT 0,
    space_id         integer      NOT NULL DEFAULT 0,
    message_type     varchar(200) NOT NULL,
    idempotency_key  varchar(128) NOT NULL,
    request_hash     char(64)     NOT NULL,
    status           smallint     NOT NULL,
    locked_until     timestamptz  NOT NULL,
    response_type    text         NULL,
    response_json    jsonb        NULL,
    created_date     timestamptz  NOT NULL DEFAULT now(),
    completed_date   timestamptz  NULL,
    CONSTRAINT ux_idempotency_record_scope UNIQUE (user_id, api_key_id, space_id, message_type, idempotency_key)
);

CREATE INDEX IF NOT EXISTS ix_idempotency_record_created_date ON idempotency_record (created_date);
