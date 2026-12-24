-- Two-factor authentication (generic factor-based MFA, v1 TOTP) and instance-wide enforcement settings.
-- Relies on user_account.sign_in_version (added by 20261224_add_user_account_sign_in_version.sql) for session revocation.
-- Additive and re-runnable.
SET LOCAL lock_timeout = '10s';

CREATE TABLE IF NOT EXISTS authentication_settings
(
    id integer PRIMARY KEY CHECK (id = 1),
    require_two_factor boolean NOT NULL DEFAULT false,
    two_factor_policy_version bigint NOT NULL DEFAULT 0,
    two_factor_enforced_at timestamptz NULL,
    created_date timestamptz NOT NULL DEFAULT now(),
    created_by integer NOT NULL DEFAULT 8888,
    last_modified_date timestamptz NOT NULL DEFAULT now(),
    last_modified_by integer NOT NULL DEFAULT 8888
);

INSERT INTO authentication_settings (id, require_two_factor, two_factor_policy_version)
VALUES (1, false, 0)
ON CONFLICT (id) DO NOTHING;

CREATE TABLE IF NOT EXISTS user_account_mfa
(
    user_account_id integer PRIMARY KEY REFERENCES user_account(id) ON DELETE CASCADE,
    factor_type varchar(32) NOT NULL DEFAULT 'totp',
    secret_ciphertext text NULL,
    pending_secret_ciphertext text NULL,
    enabled_at timestamptz NULL,
    last_accepted_timestep bigint NULL,
    reenrollment_required boolean NOT NULL DEFAULT false,
    updated_at timestamptz NOT NULL DEFAULT now()
);

CREATE INDEX IF NOT EXISTS ix_user_account_mfa_stale_pending
    ON user_account_mfa (updated_at)
    WHERE enabled_at IS NULL AND secret_ciphertext IS NULL AND reenrollment_required = false;

CREATE TABLE IF NOT EXISTS mfa_auth_challenge
(
    id uuid PRIMARY KEY,
    user_account_id integer NOT NULL REFERENCES user_account(id) ON DELETE CASCADE,
    token_hash char(64) NOT NULL,
    purpose varchar(32) NOT NULL CHECK (purpose IN ('password_change', 'enrollment', 'login_verify')),
    expires_at timestamptz NOT NULL,
    failed_attempts integer NOT NULL DEFAULT 0,
    consumed_at timestamptz NULL,
    created_at timestamptz NOT NULL DEFAULT now()
);

CREATE UNIQUE INDEX IF NOT EXISTS ux_mfa_auth_challenge_token_hash
    ON mfa_auth_challenge (token_hash);

CREATE INDEX IF NOT EXISTS ix_mfa_auth_challenge_user_active
    ON mfa_auth_challenge (user_account_id)
    WHERE consumed_at IS NULL;

CREATE INDEX IF NOT EXISTS ix_mfa_auth_challenge_expires_at
    ON mfa_auth_challenge (expires_at);

CREATE INDEX IF NOT EXISTS ix_mfa_auth_challenge_consumed_at
    ON mfa_auth_challenge (consumed_at)
    WHERE consumed_at IS NOT NULL;

CREATE TABLE IF NOT EXISTS mfa_recovery_code
(
    id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    user_account_id integer NOT NULL REFERENCES user_account(id) ON DELETE CASCADE,
    code_hash char(64) NOT NULL,
    created_at timestamptz NOT NULL DEFAULT now(),
    used_at timestamptz NULL
);

CREATE UNIQUE INDEX IF NOT EXISTS ux_mfa_recovery_code_user_hash
    ON mfa_recovery_code (user_account_id, code_hash);

CREATE TABLE IF NOT EXISTS mfa_rate_limit
(
    scope varchar(32) NOT NULL,
    subject_hash char(64) NOT NULL,
    window_started_at timestamptz NOT NULL,
    attempts integer NOT NULL DEFAULT 0,
    blocked_until timestamptz NULL,
    PRIMARY KEY (scope, subject_hash)
);

CREATE INDEX IF NOT EXISTS ix_mfa_rate_limit_window_started_at
    ON mfa_rate_limit (window_started_at);
