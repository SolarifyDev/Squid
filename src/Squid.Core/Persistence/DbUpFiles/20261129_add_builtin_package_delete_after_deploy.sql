-- Ephemeral uploads of the built-in feed. Additive and re-runnable: every existing version reads as a kept version whose file is stored (false / NULL), exactly
-- as before. delete_after_deploy marks a version pushed to be removed once its deployments end; blob_deleted_date records when its file was removed, while the
-- row itself (and every release, deployment and log that refers to it) stays.
ALTER TABLE builtin_package ADD COLUMN IF NOT EXISTS delete_after_deploy boolean NOT NULL DEFAULT false;
ALTER TABLE builtin_package ADD COLUMN IF NOT EXISTS blob_deleted_date timestamptz NULL;
