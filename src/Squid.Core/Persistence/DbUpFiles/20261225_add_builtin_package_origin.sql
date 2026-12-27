-- Where a pushed version came from (how it arrived and, when it was given, its commit), stored as JSON next to the version. Additive and re-runnable: rows
-- pushed before this column existed keep NULL, which reads as "not known".
ALTER TABLE builtin_package ADD COLUMN IF NOT EXISTS origin jsonb NULL;
