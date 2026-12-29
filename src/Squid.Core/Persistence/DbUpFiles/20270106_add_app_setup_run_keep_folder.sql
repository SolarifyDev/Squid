-- The folder whose files the app keeps, as given with the run: null leaves it as it is for the app, an empty text stops keeping one. An older server leaves it null and never looks at it.
ALTER TABLE app_setup_run ADD COLUMN IF NOT EXISTS keep_folder text;
