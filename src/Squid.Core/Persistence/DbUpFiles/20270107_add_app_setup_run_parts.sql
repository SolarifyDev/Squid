-- The parts given with the run, as JSON: null leaves the app those it has, an empty list makes it one program. An older server leaves it null and never looks at it.
ALTER TABLE app_setup_run ADD COLUMN IF NOT EXISTS parts text;
