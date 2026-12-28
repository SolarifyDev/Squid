-- Where a run fetches what it publishes from, such as a public Git address, and what it found there: a cleaned address, never a credential. NULL for a package that was uploaded.
-- Such a run knows its version only once it has fetched it.
ALTER TABLE app_setup_run ADD COLUMN IF NOT EXISTS source jsonb NULL;
ALTER TABLE app_setup_run ALTER COLUMN version DROP NOT NULL;
