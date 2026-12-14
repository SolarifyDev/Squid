ALTER TABLE runbook ADD COLUMN IF NOT EXISTS run_retention_policy jsonb NULL;
ALTER TABLE space ADD COLUMN IF NOT EXISTS default_runbook_run_retention_policy jsonb NULL;

CREATE INDEX IF NOT EXISTS ix_runbook_run_retention
    ON runbook_run (runbook_id, environment_id, created_date DESC, id DESC);

-- The foreign keys protect published and referenced snapshots. An explicit Runbook deletion may remove them.
CREATE OR REPLACE TRIGGER tr_runbook_snapshot_immutable
    BEFORE UPDATE ON runbook_snapshot
    FOR EACH ROW EXECUTE FUNCTION prevent_runbook_snapshot_mutation();
