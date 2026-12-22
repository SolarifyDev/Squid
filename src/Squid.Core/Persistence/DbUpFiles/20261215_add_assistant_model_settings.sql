-- The assistant's model connection: one row for the whole instance (id is always 1). The row is created by the first save or connection test, so
-- an instance that never configures the assistant has none. api_key and tested_fingerprint are encrypted at rest by the application; the key is
-- never returned by the API. tested_fingerprint identifies the endpoint, format, model and key of the last fully passing connection test.
-- Additive and re-runnable.
CREATE TABLE IF NOT EXISTS assistant_model_settings
(
    id integer PRIMARY KEY CHECK (id = 1),
    enabled boolean NOT NULL DEFAULT false,
    format varchar(64) NOT NULL DEFAULT 'openai-chat',
    endpoint varchar(2048) NOT NULL DEFAULT '',
    model varchar(255) NOT NULL DEFAULT '',
    api_key text NULL,
    max_concurrent_conversations integer NOT NULL DEFAULT 3,
    max_turns_per_run integer NOT NULL DEFAULT 25,
    max_output_tokens_per_turn integer NOT NULL DEFAULT 4096,
    max_run_duration_seconds integer NOT NULL DEFAULT 300,
    tested_fingerprint text NULL,
    tested_date timestamptz NULL,
    created_date timestamptz NOT NULL DEFAULT now(),
    created_by integer NOT NULL DEFAULT 8888,
    last_modified_date timestamptz NOT NULL DEFAULT now(),
    last_modified_by integer NOT NULL DEFAULT 8888
);
