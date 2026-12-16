-- The assistant's optional run settings move into ONE jsonb column (options), so a future setting needs no column and no mapping. Keys: maxRunMinutes, maxSteps,
-- maxOutputTokens, contextWindowTokens, maxConcurrentRuns, extraRequestFields; a key that is absent is unset, which means the code default.
--
-- The four old columns stay (a replica of the previous version still reads and writes them during a rolling deploy, and they keep their NOT NULL defaults, so
-- its INSERT still works). The values they hold were never chosen by anyone when they equal the old defaults (3 / 25 / 4096 / 300 s), so those become "unset";
-- any other value is kept (seconds become minutes, rounded up; the output limit is raised to the new minimum of 256).
--
-- Re-runnable: a converted row has its old columns put back to the old defaults, so a second run finds nothing to convert and cannot undo a setting changed since;
-- keys already present in options always win over the converted ones.
ALTER TABLE assistant_model_settings ADD COLUMN IF NOT EXISTS options jsonb NOT NULL DEFAULT '{}'::jsonb;

UPDATE assistant_model_settings
SET options = jsonb_strip_nulls(jsonb_build_object(
        'maxConcurrentRuns', CASE WHEN max_concurrent_conversations <> 3 THEN max_concurrent_conversations END,
        'maxSteps', CASE WHEN max_turns_per_run <> 25 THEN max_turns_per_run END,
        'maxOutputTokens', CASE WHEN max_output_tokens_per_turn <> 4096 THEN GREATEST(max_output_tokens_per_turn, 256) END,
        'maxRunMinutes', CASE WHEN max_run_duration_seconds <> 300 THEN CEIL(max_run_duration_seconds / 60.0)::integer END
    )) || options,
    max_concurrent_conversations = 3,
    max_turns_per_run = 25,
    max_output_tokens_per_turn = 4096,
    max_run_duration_seconds = 300
WHERE max_concurrent_conversations <> 3
   OR max_turns_per_run <> 25
   OR max_output_tokens_per_turn <> 4096
   OR max_run_duration_seconds <> 300;
