-- A question to a model may be about a publish that failed: which task, the SHA-256 of the text a person read and agreed to send (never the text), and the explanation that came back.
-- Such a question says nothing of the package itself, so each kind has its own rule of one open question. No release holds the index that is replaced.
ALTER TABLE package_advice ADD COLUMN IF NOT EXISTS server_task_id integer NULL;
ALTER TABLE package_advice ADD COLUMN IF NOT EXISTS text_sha256 text NULL;
ALTER TABLE package_advice ADD COLUMN IF NOT EXISTS explanation jsonb NULL;

DROP INDEX IF EXISTS ux_package_advice_open;

CREATE UNIQUE INDEX IF NOT EXISTS ux_package_advice_open_package ON package_advice (builtin_package_id, package_sha256) WHERE server_task_id IS NULL AND status IN ('Waiting', 'Running');

CREATE UNIQUE INDEX IF NOT EXISTS ux_package_advice_open_task ON package_advice (server_task_id) WHERE server_task_id IS NOT NULL AND status IN ('Waiting', 'Running');

CREATE INDEX IF NOT EXISTS ix_package_advice_task ON package_advice (server_task_id, id) WHERE server_task_id IS NOT NULL;
