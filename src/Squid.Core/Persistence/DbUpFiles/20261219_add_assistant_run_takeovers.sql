-- How many times a run was taken over from a worker that stopped on it (its lease ran out while it was Running or Cancelling). A wake from an approval is not
-- one: it is the run continuing as designed. The claim ends a run that was taken over too often as Failed, so a run that keeps crashing its worker is not
-- handed out forever, spending model tokens on every attempt. Additive.
ALTER TABLE assistant_run ADD COLUMN IF NOT EXISTS takeovers integer NOT NULL DEFAULT 0;
