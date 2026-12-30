-- Whether variables were given with a run, for whoever publishes again after it ended: the variables themselves are gone by then. Null for a run from before this, or of an older server.
ALTER TABLE app_setup_run ADD COLUMN IF NOT EXISTS had_variables boolean;
