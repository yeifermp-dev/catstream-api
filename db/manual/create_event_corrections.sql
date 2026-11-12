-- One-off creation of event_corrections.
-- Replace every placeholder before running. This file is not valid until then.
--
-- <EVENTS_OWNER> is the role that owns public.events. That is the role that
-- applies the vision worker migrations. It should own event_corrections too.
-- <API_ROLE> is the role this API connects as. It inserts and updates corrections.
-- <WORKER_ROLE> is the vision worker role. It only reads corrections.
--
-- psql 'postgres://<DB_USER>:<DB_PASSWORD>@<DB_HOST>:<DB_PORT>/<DB_NAME>' -v ON_ERROR_STOP=1 -f db/manual/create_event_corrections.sql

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

ALTER TABLE public.event_corrections OWNER TO <EVENTS_OWNER>;
ALTER SEQUENCE public.event_corrections_id_seq OWNER TO <EVENTS_OWNER>;

GRANT SELECT, INSERT, UPDATE ON TABLE public.event_corrections TO <API_ROLE>;
GRANT USAGE ON SEQUENCE public.event_corrections_id_seq TO <API_ROLE>;
GRANT SELECT ON TABLE public.event_corrections TO <WORKER_ROLE>;
