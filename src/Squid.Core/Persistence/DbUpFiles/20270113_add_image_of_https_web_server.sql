-- The image the web server of a server with https runs, as it said at the last look. Empty: not known yet, and nothing newer is offered. An older server never looks at it.
ALTER TABLE server_https ADD COLUMN IF NOT EXISTS web_server_image text NULL;
