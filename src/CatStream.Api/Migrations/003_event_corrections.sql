-- API-owned label corrections for vision events. Safe to run more than once.
-- events.id is uuid. event_id uses that same type.
-- The worker migration 003_event_snapshots.sql adds events.snapshot_path,
-- events.predicted_label, and events.snapshot_confidence. It does not grant here.
--
-- Documented grants. Substitute the role names, or create api_role and worker_role
-- before migrating so the statements below apply them:
--   GRANT SELECT, INSERT, UPDATE ON event_corrections TO <API_ROLE>;
--   GRANT USAGE ON SEQUENCE event_corrections_id_seq TO <API_ROLE>;
--   GRANT SELECT ON event_corrections TO <WORKER_ROLE>;

CREATE TABLE IF NOT EXISTS event_corrections (
    id bigserial PRIMARY KEY,
    event_id uuid NOT NULL UNIQUE REFERENCES events (id) ON DELETE CASCADE,
    label text,
    status text NOT NULL,
    created_at timestamptz NOT NULL DEFAULT now(),
    updated_at timestamptz NOT NULL DEFAULT now(),
    CONSTRAINT event_corrections_status_check CHECK (status IN ('labeled', 'skip', 'unclear')),
    CONSTRAINT event_corrections_label_status_check CHECK ((status = 'labeled') = (label IS NOT NULL))
);

CREATE INDEX IF NOT EXISTS event_corrections_event_id_idx
    ON event_corrections (event_id);

CREATE INDEX IF NOT EXISTS event_corrections_updated_at_idx
    ON event_corrections (updated_at);

DO $$
DECLARE
    api_name text := 'api_role';
    worker_name text := 'worker_role';
BEGIN
    IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = api_name) THEN
        EXECUTE format('GRANT SELECT, INSERT, UPDATE ON TABLE public.event_corrections TO %I', api_name);
        EXECUTE format('GRANT USAGE ON SEQUENCE public.event_corrections_id_seq TO %I', api_name);
    END IF;

    IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = worker_name) THEN
        EXECUTE format('GRANT SELECT ON TABLE public.event_corrections TO %I', worker_name);
    END IF;
END
$$;
