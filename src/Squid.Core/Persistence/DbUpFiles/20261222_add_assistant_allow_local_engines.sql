-- Whether people may run the assistant on their own computer ("My computer"): the administrator's switch, kept apart from the model connection so that saving one never touches the other.
-- Additive and re-runnable; every existing row, and a row created later, is on.
ALTER TABLE assistant_model_settings ADD COLUMN IF NOT EXISTS allow_local_engines boolean NOT NULL DEFAULT true;
