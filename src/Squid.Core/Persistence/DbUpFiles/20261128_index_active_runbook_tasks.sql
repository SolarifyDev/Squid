CREATE INDEX IF NOT EXISTS ix_server_task_active_runbook
    ON server_task (state, last_modified_date)
    WHERE server_task_type = 'Runbook' AND state IN ('Pending', 'Executing');
