-- DbUp may have recorded the initial MFA schema before recovery required re-enrollment.
SET LOCAL lock_timeout = '10s';

ALTER TABLE user_account_mfa
    ADD COLUMN IF NOT EXISTS reenrollment_required boolean NOT NULL DEFAULT false;

CREATE INDEX IF NOT EXISTS ix_user_account_mfa_stale_pending
    ON user_account_mfa (updated_at)
    WHERE enabled_at IS NULL AND secret_ciphertext IS NULL AND reenrollment_required = false;

CREATE INDEX IF NOT EXISTS ix_mfa_auth_challenge_user_active
    ON mfa_auth_challenge (user_account_id)
    WHERE consumed_at IS NULL;

CREATE INDEX IF NOT EXISTS ix_mfa_auth_challenge_consumed_at
    ON mfa_auth_challenge (consumed_at)
    WHERE consumed_at IS NOT NULL;

DROP INDEX IF EXISTS ix_mfa_auth_challenge_user_expires;
