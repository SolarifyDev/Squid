-- Why publishing refused a run, and the field of the request it was about, for saying what helps. Null for a run that ended otherwise, before this, or on an older server.
ALTER TABLE app_setup_run ADD COLUMN IF NOT EXISTS result_reason text;
ALTER TABLE app_setup_run ADD COLUMN IF NOT EXISTS result_field text;
