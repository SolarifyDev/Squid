ALTER TABLE runbook ADD COLUMN IF NOT EXISTS allowed_environment_ids integer[] NOT NULL DEFAULT '{}';

ALTER TABLE runbook_run ADD COLUMN IF NOT EXISTS idempotency_key uuid NULL;
CREATE UNIQUE INDEX IF NOT EXISTS ux_runbook_run_idempotency_key
    ON runbook_run (runbook_id, initiated_by, idempotency_key)
    WHERE idempotency_key IS NOT NULL;

-- Runbook tasks share the Tentacle ticket ledger without owning a Deployment.
ALTER TABLE deployment_execution_checkpoint ALTER COLUMN deployment_id DROP NOT NULL;

-- Pending jobs created before the migration must compete for the same slot.
UPDATE server_task AS task
SET concurrency_tag = 'runbook:' || run.runbook_id || ':env-' || run.environment_id
FROM runbook_run AS run
WHERE task.id = run.server_task_id AND task.server_task_type = 'Runbook'
  AND task.state = 'Pending' AND task.concurrency_tag IS NULL;
