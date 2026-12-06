-- Every space has exactly one default machine policy. The data seeder and the space-creation path insert a space's default with ON CONFLICT DO
-- NOTHING against this index, so two replicas starting together cannot both create one. A database that already holds two defaults in one space
-- keeps starting without the index (the lowest id is used as the space's default); the notice names the spaces.
DO $$
DECLARE
    conflict text;
BEGIN
    SELECT string_agg('space ' || space_id || ' has ' || n || ' default machine policies', '; ') INTO conflict
    FROM (SELECT space_id, count(*) AS n FROM machine_policy WHERE is_default GROUP BY space_id HAVING count(*) > 1) d;

    IF conflict IS NOT NULL THEN
        RAISE NOTICE 'Machine policy default index not created: %. The lowest id of each is used as the default.', conflict;
    ELSE
        CREATE UNIQUE INDEX IF NOT EXISTS ux_machine_policy_default_per_space ON machine_policy (space_id) WHERE is_default;
    END IF;
END $$;
