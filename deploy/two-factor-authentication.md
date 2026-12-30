# Two-Factor Authentication Operations & Recovery

Two-factor authentication (2FA) is optional by default. Administrators with `AdministerSystem` can enforce it globally or per user (`IncludedUserIds` / `ExcludedUserIds`) from **Authentication Settings**.

## Before enabling forced 2FA

1. **Back up the encryption master key.**
   TOTP secrets are encrypted at rest with `Security:VariableEncryption:MasterKey` (or `Security:VariableEncryption:Keys`). Keep an offline backup of this key. If the key is lost, existing enrolled secrets cannot be decrypted and recovery codes cannot complete re-enrollment until a valid key is restored or configured.
2. **Enroll at least two `AdministerSystem` administrators.**
   Updating 2FA policy and resetting another user's 2FA both require live second-factor verification from an enrolled administrator. Having a second enrolled administrator (plus stored recovery codes) prevents lockouts if a single device is lost.
3. **Configure `TrustedProxies` behind a reverse proxy or Ingress.**
   `Authentication:TwoFactor:TrustedProxies` is empty by default so Squid never blindly trusts spoofed `X-Forwarded-For` headers. When deploying behind a Kubernetes Ingress or reverse proxy, configure the proxy IP(s) or CIDR(s) so MFA IP rate limiting buckets real client addresses instead of the proxy address:

   ```bash
   # Environment variables (Docker / Kubernetes extraEnv)
   Authentication__TwoFactor__TrustedProxies__0=10.0.0.0/8
   Authentication__TwoFactor__TrustedProxies__1=172.16.0.0/12
   ```

   If Squid sees `X-Forwarded-For` while `TrustedProxies` is empty, it logs a warning on the first occurrence. Anonymous invalid-token rate limits are isolated from password-verified sign-ins and authenticated MFA operations, but configuring `TrustedProxies` is still strongly recommended for accurate per-client throttling.

## Emergency recovery (break-glass)

If the sole enrolled administrator loses both their authenticator and recovery codes, or if the encryption master key is lost and unrecoverable, recover access directly via PostgreSQL.

Connect to the Squid PostgreSQL database (for the all-in-one container or built-in Helm PostgreSQL, exec into the container/pod and run `psql`). Always inspect rows first and wrap updates in a transaction.

### Option A: Reset a locked-out administrator's 2FA

This clears that administrator's enrolled TOTP factor, recovery codes, and active MFA challenges, and revokes their existing JWT sessions so they can sign in again:

```sql
BEGIN;

-- Verify the target user first
SELECT id, user_name, is_disabled, sign_in_version
FROM user_account
WHERE user_name = 'admin';

-- Replace <ADMIN_USER_ID> with the verified id from above
DELETE FROM user_account_mfa WHERE user_account_id = <ADMIN_USER_ID>;
DELETE FROM mfa_recovery_code WHERE user_account_id = <ADMIN_USER_ID>;
DELETE FROM mfa_auth_challenge WHERE user_account_id = <ADMIN_USER_ID>;
-- Clear active MFA rate-limit lockouts (subjects are HMAC-hashed in mfa_rate_limit)
DELETE FROM mfa_rate_limit;

UPDATE user_account
SET sign_in_version = sign_in_version + 1,
    last_modified_date = now()
WHERE id = <ADMIN_USER_ID>;

COMMIT;
```

If forced 2FA is still enabled for that user, they will be prompted to enroll a new authenticator on their next sign-in (provided the encryption master key is valid).

### Option B: Disable forced 2FA policy (instance-wide and per-user overrides)

Use this if you need to temporarily disable mandatory 2FA for everyone (for example, while recovering from a lost encryption master key):

```sql
BEGIN;

UPDATE authentication_settings
SET require_two_factor = false,
    two_factor_enforced_at = NULL,
    two_factor_policy_version = two_factor_policy_version + 1,
    last_modified_date = now()
WHERE id = 1;

DELETE FROM user_two_factor_policy;
DELETE FROM mfa_rate_limit;

COMMIT;
```

### Option C: Recovering after an unrecoverable master key loss

1. First check whether `Security:VariableEncryption:MasterKey` / `Keys` can be restored from backups or your cluster Secret (`existingSecret` key `master-key`).
2. Only if the key is permanently lost:
   - Run **Option B** to disable forced 2FA.
   - Clear enrolled rows encrypted under the lost key and revoke active sessions for affected users:
     ```sql
     BEGIN;

     UPDATE user_account
     SET sign_in_version = sign_in_version + 1,
         last_modified_date = now()
     WHERE id IN (SELECT user_account_id FROM user_account_mfa);

     DELETE FROM user_account_mfa;
     DELETE FROM mfa_recovery_code;
     DELETE FROM mfa_auth_challenge;
     DELETE FROM mfa_rate_limit;

     COMMIT;
     ```
   - Configure a new strong `Security:VariableEncryption:MasterKey`, restart Squid, and have administrators and users re-enroll 2FA.
