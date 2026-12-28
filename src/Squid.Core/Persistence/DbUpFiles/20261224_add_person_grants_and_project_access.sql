-- Who may see and change a project. A role can be granted to one person as well as to a team, and a project can stop following the roles held on its space or group.
-- Additive and re-runnable. Every existing grant keeps its team and every existing project follows the access of its space, which is today's behaviour.
-- Gives up instead of holding every request behind a long transaction; the next start tries again. The scripts after this one run in the same transaction, with these locks held, so the limit is left on for them.
SET LOCAL lock_timeout = '10s';

ALTER TABLE scoped_user_role ALTER COLUMN team_id DROP NOT NULL;
ALTER TABLE scoped_user_role ADD COLUMN IF NOT EXISTS user_id integer NULL REFERENCES user_account (id) ON DELETE CASCADE;

-- An empty project list has always meant every project. A grant given on chosen projects says so here, so losing its last project leaves it covering none.
ALTER TABLE scoped_user_role ADD COLUMN IF NOT EXISTS limited_to_projects boolean NOT NULL DEFAULT false;

ALTER TABLE scoped_user_role DROP CONSTRAINT IF EXISTS ck_scoped_user_role_one_holder;
ALTER TABLE scoped_user_role ADD CONSTRAINT ck_scoped_user_role_one_holder CHECK (num_nonnulls(team_id, user_id) = 1);

CREATE INDEX IF NOT EXISTS ix_scoped_user_role_user_id ON scoped_user_role (user_id) WHERE user_id IS NOT NULL;

-- 1 private, 2 open to the space; a project without a row follows the access of its space. No foreign key: the row stays when its project is deleted, so what the project
-- leaves behind (releases, deployments, tasks, events) is not shown to more people than before.
CREATE TABLE IF NOT EXISTS project_access (
    project_id integer NOT NULL,
    space_id integer NOT NULL,
    access integer NOT NULL,
    CONSTRAINT pk_project_access PRIMARY KEY (project_id)
);

-- Every request asks which spaces hold a private or an open project.
CREATE INDEX IF NOT EXISTS ix_project_access_space_id_access ON project_access (space_id, access);
