-- Harden MFA enrollment (bind pending secrets to a single challenge/session) and
-- MFA rate limiting (track consecutive account lockouts for exponential backoff).
-- Additive and re-runnable.
SET LOCAL lock_timeout = '10s';

ALTER TABLE user_account_mfa
    ADD COLUMN IF NOT EXISTS pending_enrollment_scope varchar(128) NULL;

ALTER TABLE mfa_rate_limit
    ADD COLUMN IF NOT EXISTS consecutive_blocks integer NOT NULL DEFAULT 0;
