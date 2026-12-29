-- What was done with the databases Squid made for apps: every backup and every restore, who asked for it (null: Squid itself, once a day) and how it ended. One that has no end yet is being worked on or waits for that.
-- No foreign keys: the data is still on the server when the app or the server is deleted.
CREATE TABLE IF NOT EXISTS app_database_work (
    id serial PRIMARY KEY,
    volume_id integer NOT NULL,
    kind varchar(20) NOT NULL,
    file varchar(100) NULL,
    from_file varchar(100) NULL,
    is_on_server boolean NOT NULL DEFAULT false,
    size_bytes bigint NULL,
    is_much_smaller boolean NOT NULL DEFAULT false,
    code varchar(50) NULL,
    detail text NULL,
    asked_by integer NULL,
    created_date timestamptz NOT NULL,
    started_date timestamptz NULL,
    ended_date timestamptz NULL
);

CREATE INDEX IF NOT EXISTS ix_app_database_work_volume ON app_database_work (volume_id, id);

-- One at a time for each database.
CREATE UNIQUE INDEX IF NOT EXISTS ux_app_database_work_open ON app_database_work (volume_id) WHERE ended_date IS NULL;
