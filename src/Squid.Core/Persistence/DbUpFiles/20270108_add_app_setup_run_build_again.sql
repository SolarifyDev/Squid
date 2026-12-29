-- Whoever started the run asked for the image to be built anew. False, as an older server leaves it: an image that was built from the same files is used again. An older server never looks at it.
ALTER TABLE app_setup_run ADD COLUMN IF NOT EXISTS build_again boolean NOT NULL DEFAULT false;
