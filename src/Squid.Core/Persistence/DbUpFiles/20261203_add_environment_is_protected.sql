-- Protected environments: an AI agent's change to one will need a person's approval. Every existing environment is unprotected, so nothing changes.
ALTER TABLE environment ADD COLUMN IF NOT EXISTS is_protected boolean NOT NULL DEFAULT false;
