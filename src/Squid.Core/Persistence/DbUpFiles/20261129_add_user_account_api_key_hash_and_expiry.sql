-- API keys are authenticated by the SHA-256 of the presented value (key_hash) instead of the plaintext api_key column, and can expire.
-- Additive only: api_key keeps every existing value and its unique index, so replicas still running the plaintext lookup
-- (api_key = presented AND NOT is_disabled) keep authenticating existing keys during a rolling upgrade and after a rollback.
ALTER TABLE user_account_api_key ADD COLUMN IF NOT EXISTS key_hash character varying(64);
ALTER TABLE user_account_api_key ADD COLUMN IF NOT EXISTS key_hint character varying(16);
ALTER TABLE user_account_api_key ADD COLUMN IF NOT EXISTS expires_at timestamp with time zone;
ALTER TABLE user_account_api_key ADD COLUMN IF NOT EXISTS last_used_at timestamp with time zone;
ALTER TABLE user_account_api_key ADD COLUMN IF NOT EXISTS kind smallint NOT NULL DEFAULT 1;

-- Derives key_hash, key_hint and kind for any row written without a hash: the rows that exist now, and keys that replicas still on the
-- previous release create (they only write api_key). Rows written by the current code carry their hash and are left alone.
-- kind 2 = bootstrap: the internal user (8888) keys with the install-script descriptions; ApiKeyKindsTests pins these literals to the C# constants.
CREATE OR REPLACE FUNCTION user_account_api_key_derive_hash() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    IF NEW.key_hash IS NULL AND NEW.api_key IS NOT NULL THEN
        NEW.key_hash := encode(sha256(convert_to(NEW.api_key, 'UTF8')), 'hex');
        NEW.key_hint := left(NEW.api_key, 4);

        IF NEW.user_account_id = 8888 AND NEW.description IN ('Tentacle install bootstrap (system-shared, rotate via admin endpoint)', 'Kubernetes Agent install bootstrap (system-shared, rotate via admin endpoint)') THEN
            NEW.kind := 2;
        END IF;
    END IF;

    RETURN NEW;
END $$;

DROP TRIGGER IF EXISTS tr_user_account_api_key_derive_hash ON user_account_api_key;

CREATE TRIGGER tr_user_account_api_key_derive_hash BEFORE INSERT OR UPDATE ON user_account_api_key FOR EACH ROW EXECUTE FUNCTION user_account_api_key_derive_hash();

-- Backfill: a no-op update fires the trigger on every row that has no hash yet. api_key is not touched.
UPDATE user_account_api_key SET kind = kind WHERE key_hash IS NULL;

CREATE UNIQUE INDEX IF NOT EXISTS ux_user_account_api_key_key_hash ON user_account_api_key USING btree (key_hash) WHERE key_hash IS NOT NULL;
