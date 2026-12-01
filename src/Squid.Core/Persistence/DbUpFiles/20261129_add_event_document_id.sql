-- The audited document's own id on document Created/Modified/Deleted events, so the history of one
-- account, certificate or target can be listed exactly (its type is references_json->>'DocumentType').
-- Nullable and additive: events recorded before this have no id and simply do not match the filter.
ALTER TABLE event ADD COLUMN IF NOT EXISTS document_id integer;

CREATE INDEX IF NOT EXISTS ix_event_document ON event (document_id, id) WHERE document_id IS NOT NULL;
