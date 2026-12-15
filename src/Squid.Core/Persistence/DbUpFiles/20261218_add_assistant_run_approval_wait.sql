-- A run that asked for a plan to be applied waits for the person's approval instead of looping: its status is AwaitingApproval and it keeps, until the
-- decision (or the approval's expiry) wakes it, what it needs to apply the plan itself: the plan id, the id of the tool call that asked and the exact
-- arguments the model sent. A waiting run holds no lease. It counts as active (a conversation still has at most one active run) and is claimable once
-- awaiting_until has passed. Additive except the two indexes, which are recreated to include the new status.
ALTER TABLE assistant_run ADD COLUMN IF NOT EXISTS awaiting_plan_id text NULL;
ALTER TABLE assistant_run ADD COLUMN IF NOT EXISTS awaiting_tool_call_id text NULL;
ALTER TABLE assistant_run ADD COLUMN IF NOT EXISTS awaiting_arguments_json text NULL;
ALTER TABLE assistant_run ADD COLUMN IF NOT EXISTS awaiting_until timestamptz NULL;

DROP INDEX IF EXISTS ux_assistant_run_active_per_conversation;
CREATE UNIQUE INDEX IF NOT EXISTS ux_assistant_run_active_per_conversation ON assistant_run (conversation_id) WHERE status IN ('Queued', 'Running', 'Cancelling', 'AwaitingApproval');

DROP INDEX IF EXISTS ix_assistant_run_claimable;
CREATE INDEX IF NOT EXISTS ix_assistant_run_claimable ON assistant_run (created_date) WHERE status IN ('Queued', 'Running', 'Cancelling', 'AwaitingApproval');
