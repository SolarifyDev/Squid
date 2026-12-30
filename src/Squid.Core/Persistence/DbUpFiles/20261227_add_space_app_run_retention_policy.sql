-- How long a space keeps the finished runs of its apps. Same form as default_runbook_run_retention_policy; NULL is the default of the server.
ALTER TABLE space ADD COLUMN IF NOT EXISTS app_run_retention_policy jsonb NULL;
