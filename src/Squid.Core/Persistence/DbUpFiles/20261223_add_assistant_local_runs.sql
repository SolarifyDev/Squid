-- A run of a person's own computer, on top of what 20261222 added. Per run: the hash of the token its current attempt's harness calls /mcp with (cleared when the attempt
-- ends), the runner and the harness that worked on it, what the next attempt is asked (a person's message is the conversation's last one; an approval's outcome is kept here), and when
-- the run last became Queued (a run put back after an approval is not "queued for two minutes" because it was created yesterday). Additive and re-runnable.
ALTER TABLE assistant_run ADD COLUMN IF NOT EXISTS run_token_hash char(64) NULL;
ALTER TABLE assistant_run ADD COLUMN IF NOT EXISTS runner_id uuid NULL;
ALTER TABLE assistant_run ADD COLUMN IF NOT EXISTS harness_version varchar(64) NULL;
ALTER TABLE assistant_run ADD COLUMN IF NOT EXISTS model varchar(128) NULL;
ALTER TABLE assistant_run ADD COLUMN IF NOT EXISTS input_kind varchar(16) NULL;
ALTER TABLE assistant_run ADD COLUMN IF NOT EXISTS input_text text NULL;
ALTER TABLE assistant_run ADD COLUMN IF NOT EXISTS queued_date timestamptz NULL;

CREATE UNIQUE INDEX IF NOT EXISTS ux_assistant_run_token_hash ON assistant_run (run_token_hash) WHERE run_token_hash IS NOT NULL;

-- What a runner reported during an attempt, kept until the attempt's turn is saved as messages: its text (seq makes a repeated call a no-op) and the Squid tool calls its harness made
-- through /mcp (the server's own record of them: a runner cannot claim a tool ran). text_seq is the last piece of text the runner had sent when the call was made: it orders
-- the text and the calls when the turn is stored.
CREATE TABLE IF NOT EXISTS assistant_run_text
(
    run_id uuid NOT NULL REFERENCES assistant_run (id) ON DELETE CASCADE,
    attempt integer NOT NULL,
    seq integer NOT NULL,
    text text NOT NULL,
    PRIMARY KEY (run_id, attempt, seq)
);

CREATE TABLE IF NOT EXISTS assistant_run_tool_call
(
    run_id uuid NOT NULL REFERENCES assistant_run (id) ON DELETE CASCADE,
    attempt integer NOT NULL,
    seq integer NOT NULL,
    tool_call_id varchar(64) NOT NULL,
    name varchar(128) NOT NULL,
    arguments_json text NOT NULL,
    result_text text NULL,
    is_error boolean NOT NULL DEFAULT false,
    awaiting_plan_id text NULL,
    text_seq integer NOT NULL DEFAULT 0,
    PRIMARY KEY (run_id, attempt, seq)
);
