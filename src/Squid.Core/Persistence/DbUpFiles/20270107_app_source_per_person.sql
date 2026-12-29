-- Until a package is an app, everybody who tries to publish it has a row of their own, so that nobody replaces the access token of somebody else. An app has one row.
-- The run that makes the app moves the token of its person there and deletes the other rows of the package, in one transaction.
CREATE UNIQUE INDEX IF NOT EXISTS ux_app_source_app ON app_source (project_id) WHERE project_id IS NOT NULL;

CREATE UNIQUE INDEX IF NOT EXISTS ux_app_source_person ON app_source (space_id, lower(package_id), user_id) WHERE project_id IS NULL;

DROP INDEX IF EXISTS ux_app_source_package;
