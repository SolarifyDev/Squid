-- The variables a run gives the app it publishes, as one encrypted text; null when it gives none, and again as soon as the run waits for its deployment or is over. An older server never looks at it.
ALTER TABLE app_setup_run ADD COLUMN IF NOT EXISTS protected_variables text NULL;
