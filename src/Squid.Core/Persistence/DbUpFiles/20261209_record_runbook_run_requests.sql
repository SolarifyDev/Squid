-- Keep accepted request keys for the lifetime of their Runbook, independently
-- of run history. A concurrent or older writer must reserve the key in the
-- same transaction as the task/run; a duplicate rolls the entire insert back.
CREATE TABLE IF NOT EXISTS runbook_run_request (
    runbook_id integer NOT NULL REFERENCES runbook (id) ON DELETE CASCADE,
    initiated_by integer NOT NULL,
    idempotency_key uuid NOT NULL,
    CONSTRAINT pk_runbook_run_request PRIMARY KEY (runbook_id, initiated_by, idempotency_key)
);

CREATE OR REPLACE FUNCTION record_runbook_run_request() RETURNS trigger
LANGUAGE plpgsql AS $$
BEGIN
    INSERT INTO runbook_run_request (runbook_id, initiated_by, idempotency_key)
    VALUES (NEW.runbook_id, NEW.initiated_by, NEW.idempotency_key);
    RETURN NEW;
END;
$$;

CREATE OR REPLACE TRIGGER tr_record_runbook_run_request
    AFTER INSERT ON runbook_run
    FOR EACH ROW WHEN (NEW.idempotency_key IS NOT NULL)
    EXECUTE FUNCTION record_runbook_run_request();

INSERT INTO runbook_run_request (runbook_id, initiated_by, idempotency_key)
SELECT runbook_id, initiated_by, idempotency_key FROM runbook_run
WHERE idempotency_key IS NOT NULL
ON CONFLICT DO NOTHING;
