-- The file of the version when the run was started: the run publishes that one or nothing. Null for a run of an older server, and when there was no such version yet. An older server never looks at it.
ALTER TABLE app_setup_run ADD COLUMN IF NOT EXISTS package_sha256 text NULL;
