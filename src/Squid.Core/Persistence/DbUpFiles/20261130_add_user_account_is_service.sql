-- Service accounts: users that never log in interactively and act only through API keys. Every existing user is a person.
ALTER TABLE user_account ADD COLUMN IF NOT EXISTS is_service boolean NOT NULL DEFAULT false;
