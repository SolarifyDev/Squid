-- Whoever started the run asked for the image to be built anew: one value for all publishes of the run, so that they build once. Null, as an older server leaves it: an image that was built from the same files is used again. An older server never looks at it.
ALTER TABLE app_setup_run ADD COLUMN IF NOT EXISTS build_again_request uuid NULL;
