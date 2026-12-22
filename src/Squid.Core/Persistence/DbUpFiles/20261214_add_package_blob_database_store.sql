-- Storage of the package store's "Database" backend, for deployments with no persistent volume. A blob is a key (package_blob) that points at
-- content (package_blob_content), which is a run of fixed-size chunks (package_blob_chunk). Content is kept once per SHA-256: two keys with the
-- same bytes share one content row, and the last key to let go of it removes it (done in application code under one advisory lock, so a delete
-- never removes content that another write has just started to point at). A write stages its content row and chunks in one transaction, so a
-- half-written blob is never visible. No foreign key to package_store: a store's blobs are told apart by store_namespace, a setting of the store.
CREATE TABLE IF NOT EXISTS package_blob_content (
    id            uuid         PRIMARY KEY,
    sha256        char(64)     NULL,
    size_bytes    bigint       NOT NULL,
    chunk_count   integer      NOT NULL,
    created_date  timestamptz  NOT NULL DEFAULT now()
);

-- NULL while a write is still staging its content; unique once published. NULLs never collide.
CREATE UNIQUE INDEX IF NOT EXISTS ux_package_blob_content_sha256 ON package_blob_content (sha256);

CREATE TABLE IF NOT EXISTS package_blob_chunk (
    content_id  uuid     NOT NULL REFERENCES package_blob_content (id) ON DELETE CASCADE,
    ordinal     integer  NOT NULL,
    data        bytea    NOT NULL,
    PRIMARY KEY (content_id, ordinal)
);

-- Packages are mostly already compressed, so the server must not spend CPU trying to compress the chunks again.
ALTER TABLE package_blob_chunk ALTER COLUMN data SET STORAGE EXTERNAL;

CREATE TABLE IF NOT EXISTS package_blob (
    store_namespace      varchar(100)  NOT NULL DEFAULT '',
    key                  varchar(1024) NOT NULL,
    content_id           uuid          NOT NULL REFERENCES package_blob_content (id),
    size_bytes           bigint        NOT NULL,
    created_date         timestamptz   NOT NULL DEFAULT now(),
    last_modified_date   timestamptz   NOT NULL DEFAULT now(),
    PRIMARY KEY (store_namespace, key)
);

CREATE INDEX IF NOT EXISTS ix_package_blob_content_id ON package_blob (content_id);
