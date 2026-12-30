-- What whoever started a run approved: how many publishes of the same file to the same place, and until when. Null, as an older server leaves it: one.
ALTER TABLE app_setup_run ADD COLUMN IF NOT EXISTS max_publishes integer NULL;
ALTER TABLE app_setup_run ADD COLUMN IF NOT EXISTS approved_until timestamptz NULL;

-- What Squid itself changed for this publish, because of how the one before it ended; null for the first.
ALTER TABLE app_setup_attempt ADD COLUMN IF NOT EXISTS changed varchar(50) NULL;
ALTER TABLE app_setup_attempt ADD COLUMN IF NOT EXISTS changed_from text NULL;
ALTER TABLE app_setup_attempt ADD COLUMN IF NOT EXISTS changed_to text NULL;
