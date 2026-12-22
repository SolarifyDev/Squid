-- Who may see and change a project. A role can be granted to one person as well as to a team, and a project can stop following the roles held on its space or group.
-- Additive and re-runnable. Every existing grant keeps its team and every existing project keeps access 0 (follows space access), which is today's behaviour.
-- Gives up instead of holding every request behind a long transaction; the next start tries again.
SET LOCAL lock_timeout = '10s';

ALTER TABLE scoped_user_role ALTER COLUMN team_id DROP NOT NULL;
ALTER TABLE scoped_user_role ADD COLUMN IF NOT EXISTS user_id integer NULL REFERENCES user_account (id) ON DELETE CASCADE;

-- An empty project list has always meant every project. A grant given on chosen projects says so here, so losing its last project leaves it covering none.
ALTER TABLE scoped_user_role ADD COLUMN IF NOT EXISTS limited_to_projects boolean NOT NULL DEFAULT false;

ALTER TABLE scoped_user_role DROP CONSTRAINT IF EXISTS ck_scoped_user_role_one_holder;
ALTER TABLE scoped_user_role ADD CONSTRAINT ck_scoped_user_role_one_holder CHECK (num_nonnulls(team_id, user_id) = 1);

CREATE INDEX IF NOT EXISTS ix_scoped_user_role_user_id ON scoped_user_role (user_id) WHERE user_id IS NOT NULL;

-- 0 follows space access, 1 private, 2 open to the space.
ALTER TABLE project ADD COLUMN IF NOT EXISTS access integer NOT NULL DEFAULT 0;

CREATE INDEX IF NOT EXISTS ix_project_access ON project (space_id, access) WHERE access <> 0;

-- The scripts after this one wait as they did.
SET LOCAL lock_timeout TO DEFAULT;
