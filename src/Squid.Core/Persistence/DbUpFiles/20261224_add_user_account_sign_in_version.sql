-- What a web sign-in must carry to be accepted: a password change, a reset or disabling the account adds one, which ends the sign-ins made before it. Existing sign-ins carry none, which counts as 0, so nobody is signed out.
ALTER TABLE user_account ADD COLUMN IF NOT EXISTS sign_in_version integer NOT NULL DEFAULT 0;
