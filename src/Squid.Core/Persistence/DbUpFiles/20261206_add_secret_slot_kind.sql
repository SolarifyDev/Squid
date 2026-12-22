-- Which way a secret slot's value goes: 1 (Fill) a person enters it for their AI agent's plan, as every slot so far; 2 (Reveal) the server kept
-- a value an AI agent's call produced (a new API key) for the person who owns the agent's key, to view once on the same page. Existing rows are
-- fill slots, so the default keeps them as they are.
ALTER TABLE secret_slot ADD COLUMN IF NOT EXISTS kind smallint NOT NULL DEFAULT 1;
