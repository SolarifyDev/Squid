-- The in-product assistant's conversations and the runs that answer them. A conversation belongs to one person in one space. A run is one answer: it is
-- claimed by a worker on any replica under a lease, and every write the run makes names the attempt that wrote it (attempt is the fence: a worker that lost its
-- lease writes nothing). A conversation has at most one active run. Events are what a client streams while a run works. Additive and re-runnable.
CREATE TABLE IF NOT EXISTS assistant_conversation
(
    id uuid NOT NULL PRIMARY KEY,
    user_id integer NOT NULL,
    space_id integer NOT NULL,
    title varchar(200) NOT NULL DEFAULT '',
    created_date timestamptz NOT NULL DEFAULT now(),
    updated_date timestamptz NOT NULL DEFAULT now()
);

CREATE INDEX IF NOT EXISTS ix_assistant_conversation_user_updated ON assistant_conversation (user_id, updated_date DESC);

CREATE TABLE IF NOT EXISTS assistant_message
(
    conversation_id uuid NOT NULL REFERENCES assistant_conversation (id) ON DELETE CASCADE,
    seq integer NOT NULL,
    role varchar(16) NOT NULL,
    content_json text NOT NULL,
    created_date timestamptz NOT NULL DEFAULT now(),
    PRIMARY KEY (conversation_id, seq)
);

CREATE TABLE IF NOT EXISTS assistant_run
(
    id uuid NOT NULL PRIMARY KEY,
    conversation_id uuid NOT NULL REFERENCES assistant_conversation (id) ON DELETE CASCADE,
    status varchar(16) NOT NULL,
    attempt integer NOT NULL DEFAULT 0,
    lease_owner text NULL,
    lease_until timestamptz NULL,
    error_kind varchar(32) NULL,
    error_message varchar(500) NULL,
    input_tokens bigint NOT NULL DEFAULT 0,
    output_tokens bigint NOT NULL DEFAULT 0,
    created_date timestamptz NOT NULL DEFAULT now(),
    started_date timestamptz NULL,
    finished_date timestamptz NULL
);

-- At most one active run per conversation: the database says no to a second send while one is working.
CREATE UNIQUE INDEX IF NOT EXISTS ux_assistant_run_active_per_conversation ON assistant_run (conversation_id) WHERE status IN ('Queued', 'Running', 'Cancelling');

CREATE INDEX IF NOT EXISTS ix_assistant_run_claimable ON assistant_run (created_date) WHERE status IN ('Queued', 'Running', 'Cancelling');

CREATE TABLE IF NOT EXISTS assistant_event
(
    run_id uuid NOT NULL REFERENCES assistant_run (id) ON DELETE CASCADE,
    seq bigint NOT NULL,
    kind varchar(32) NOT NULL,
    payload_json text NOT NULL,
    created_date timestamptz NOT NULL DEFAULT now(),
    PRIMARY KEY (run_id, seq)
);
