-- What the last look at the web server of a server with https found, and when. Empty: nothing wrong is known, as before. An older server never looks at it.
ALTER TABLE server_https ADD COLUMN IF NOT EXISTS web_server_code varchar(50) NULL;
ALTER TABLE server_https ADD COLUMN IF NOT EXISTS web_server_detail text NULL;
ALTER TABLE server_https ADD COLUMN IF NOT EXISTS checked_date timestamptz NULL;
