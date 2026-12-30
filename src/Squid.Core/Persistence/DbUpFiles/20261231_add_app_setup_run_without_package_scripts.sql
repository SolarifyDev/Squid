-- Whoever started the run agreed that the PreDeploy and PostDeploy scripts of the package are not run. False, as an older server leaves it: publishing asks. An older server never looks at it.
ALTER TABLE app_setup_run ADD COLUMN IF NOT EXISTS without_package_scripts boolean NOT NULL DEFAULT false;
