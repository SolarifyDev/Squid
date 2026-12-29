-- The databases Squid makes for apps. A volume is written down before the run that makes it, and is_made says that the server reported it: only then has it to be there the next time. The volumes known until now were all
-- reported. The version is the main version of the database, which its files can only be read by.
ALTER TABLE server_volume ADD COLUMN IF NOT EXISTS is_made boolean NOT NULL DEFAULT true;
ALTER TABLE server_volume ADD COLUMN IF NOT EXISTS version integer NULL;

-- What a run that publishes an app was asked for: null leaves it as it is for the app, an empty text stops giving it one. An older server leaves both null and never looks at them.
ALTER TABLE app_setup_run ADD COLUMN IF NOT EXISTS database text;
ALTER TABLE app_setup_run ADD COLUMN IF NOT EXISTS database_variable text;
