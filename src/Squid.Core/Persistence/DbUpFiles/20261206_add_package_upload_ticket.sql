-- One row per package upload ticket: written when the ticket is issued (pending), taken by the one upload storing its file (is_uploading, a
-- single atomic write, upload_started_at), then uploaded (with what was stored) or failed (with why: a refused or broken-off upload; the same
-- ticket can be sent again while it lives). The id is
-- the ticket's public id (its random one-use id), never the ticket. Only the user it was issued to reads it. No foreign keys: deleting a user, a
-- key or a space must never be blocked by, or cascade into, these short-lived rows. Rows are purged a day after their ticket expired.
CREATE TABLE IF NOT EXISTS package_upload_ticket (
    id                 varchar(64)   PRIMARY KEY,
    user_id            integer       NOT NULL,
    api_key_id         integer       NOT NULL DEFAULT 0,
    space_id           integer       NOT NULL,
    package_id         varchar(255)  NOT NULL,
    requested_version  text          NULL,
    mode               smallint      NOT NULL,
    state              smallint      NOT NULL,
    is_uploading       boolean       NOT NULL DEFAULT false,
    upload_started_at  timestamptz   NULL,
    version            text          NULL,
    size_bytes         bigint        NULL,
    sha256             char(64)      NULL,
    error              text          NULL,
    expires_at         timestamptz   NOT NULL,
    created_date       timestamptz   NOT NULL DEFAULT now(),
    uploaded_date      timestamptz   NULL
);

CREATE INDEX IF NOT EXISTS ix_package_upload_ticket_expires_at ON package_upload_ticket (expires_at);
