-- Where a plan waiting for approval came from, so the person who is asked can see who asked. requester_origin is the caller origin (0 a person,
-- 1 an AI-agent key, 2 MCP, 3 the in-product assistant), requester_label the name of the API key or "Squid assistant" (never the key itself),
-- run_id the assistant run that asked. All nullable: rows from before have none, and a person's own plan has no label or run.
ALTER TABLE plan_approval ADD COLUMN IF NOT EXISTS run_id uuid NULL;
ALTER TABLE plan_approval ADD COLUMN IF NOT EXISTS requester_origin smallint NULL;
ALTER TABLE plan_approval ADD COLUMN IF NOT EXISTS requester_label text NULL;
