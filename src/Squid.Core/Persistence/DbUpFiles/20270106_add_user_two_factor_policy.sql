-- Per-user two-factor authentication policy overrides (include = always required, exclude = always exempted).
-- Precedence: exclude > include > authentication_settings.require_two_factor.
-- Additive and re-runnable.
SET LOCAL lock_timeout = '10s';

CREATE TABLE IF NOT EXISTS user_two_factor_policy
(
    user_account_id integer PRIMARY KEY REFERENCES user_account(id) ON DELETE CASCADE,
    policy_mode varchar(16) NOT NULL CHECK (policy_mode IN ('include', 'exclude')),
    created_date timestamptz NOT NULL DEFAULT now(),
    created_by integer NOT NULL DEFAULT 8888,
    last_modified_date timestamptz NOT NULL DEFAULT now(),
    last_modified_by integer NOT NULL DEFAULT 8888
);

CREATE INDEX IF NOT EXISTS ix_user_two_factor_policy_mode
    ON user_two_factor_policy (policy_mode);
