-- "My computer": a person's own paired computer (a runner) answers a conversation with a harness installed there, instead of the server calling a model. A runner is
-- paired once with a one-time code and then holds a token; only hashes are stored. A conversation keeps the engine it started with, and the server's own worker never
-- takes a run of a conversation that is not its own. Additive and re-runnable.
CREATE TABLE IF NOT EXISTS assistant_runner
(
    id uuid NOT NULL PRIMARY KEY,
    user_id integer NOT NULL,
    name varchar(100) NOT NULL,
    platform varchar(64) NOT NULL DEFAULT '',
    version varchar(64) NOT NULL DEFAULT '',
    token_hash char(64) NOT NULL,
    harnesses_json text NOT NULL DEFAULT '[]',
    created_date timestamptz NOT NULL DEFAULT now(),
    last_seen_date timestamptz NULL,
    revoked_date timestamptz NULL
);

CREATE UNIQUE INDEX IF NOT EXISTS ux_assistant_runner_token_hash ON assistant_runner (token_hash);
CREATE INDEX IF NOT EXISTS ix_assistant_runner_user ON assistant_runner (user_id, created_date DESC);

-- A pairing code is single use and short lived; a person has at most one open code (a new one replaces the old).
CREATE TABLE IF NOT EXISTS assistant_runner_pairing
(
    code_hash char(64) NOT NULL PRIMARY KEY,
    user_id integer NOT NULL,
    expires_at timestamptz NOT NULL,
    used_date timestamptz NULL,
    created_date timestamptz NOT NULL DEFAULT now()
);

CREATE INDEX IF NOT EXISTS ix_assistant_runner_pairing_user ON assistant_runner_pairing (user_id);

ALTER TABLE assistant_conversation ADD COLUMN IF NOT EXISTS engine varchar(16) NOT NULL DEFAULT 'builtin';
ALTER TABLE assistant_conversation ADD COLUMN IF NOT EXISTS runner_id uuid NULL;
ALTER TABLE assistant_conversation ADD COLUMN IF NOT EXISTS harness varchar(64) NULL;

CREATE INDEX IF NOT EXISTS ix_assistant_conversation_runner ON assistant_conversation (runner_id) WHERE runner_id IS NOT NULL;
