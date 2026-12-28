-- What whoever started the run said about steps of the app that were changed by hand, and which steps they were shown. Null, as an older server leaves it: publishing asks. An older server never looks at it.
ALTER TABLE app_setup_run ADD COLUMN IF NOT EXISTS steps text;
ALTER TABLE app_setup_run ADD COLUMN IF NOT EXISTS steps_sha256 text;
