-- Whether the request an event was recorded in came from an AI agent (CallerOrigin: 0 none, 1 AI-agent key, 2 MCP, 3 assistant).
-- Nullable with no default, so replicas still on the previous release keep inserting events without it, and existing events stay
-- unknown rather than being claimed as non-agent. No index: nothing filters events by origin yet.
ALTER TABLE event ADD COLUMN IF NOT EXISTS origin smallint;
