-- The version a run was started with, when Squid had to store the same files again under another version to publish them with what was asked for. Null for every other run, and an older server never looks at it.
ALTER TABLE app_setup_run ADD COLUMN IF NOT EXISTS copied_from text;
