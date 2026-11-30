-- The API key that authenticated the request an event was recorded in. Nullable with no default, so replicas still on the previous release
-- keep inserting events without it. No foreign key: deleting or disabling a key must never be blocked by, or cascade into, the audit rows
-- that name it, and inserts stay a single-table write. No index: nothing filters events by key yet.
ALTER TABLE event ADD COLUMN IF NOT EXISTS api_key_id integer;
