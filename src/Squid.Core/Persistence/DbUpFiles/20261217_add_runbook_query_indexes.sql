CREATE INDEX IF NOT EXISTS ix_runbook_run_environment_id
    ON runbook_run (environment_id);

CREATE INDEX IF NOT EXISTS ix_runbook_run_space_id
    ON runbook_run (space_id);

CREATE INDEX IF NOT EXISTS ix_server_task_active_runbook_queue
    ON server_task (state, queue_time)
    WHERE server_task_type = 'Runbook' AND state IN ('Pending', 'Executing', 'Cancelling');
