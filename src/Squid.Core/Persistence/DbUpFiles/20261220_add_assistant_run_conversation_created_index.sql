-- Reading a conversation shows its latest run whatever its status: the newest run of one conversation by created_date. The existing indexes are partial to the
-- active statuses, so a finished run's lookup had none to use. Additive and re-runnable.
CREATE INDEX IF NOT EXISTS ix_assistant_run_conversation_created ON assistant_run (conversation_id, created_date DESC);
