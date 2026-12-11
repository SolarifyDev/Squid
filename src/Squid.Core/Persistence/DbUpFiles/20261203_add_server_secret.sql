-- Per-install secrets the server generates for itself when the configuration carries none, or carries a value published in the source
-- repository. One row per setting path; every API replica reads the same row, so they all sign and verify with the same value.
CREATE TABLE IF NOT EXISTS server_secret (
    name          varchar(200) PRIMARY KEY,
    value         text         NOT NULL,
    created_date  timestamptz  NOT NULL DEFAULT now()
);
