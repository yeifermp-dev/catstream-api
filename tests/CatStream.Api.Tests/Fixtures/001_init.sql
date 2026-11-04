-- Vendored read-model for the vision worker migration migrations/001_init.sql.
-- The worker package catstream_vision writes these tables from catstream_vision/db.py.
-- Label tokens come from catstream_vision/labels.py and training/labels.py:
--   <cat>_eating, <cat>_drinking, cat_present, human, empty.
-- This copy could not be fetched from the worker repository in this environment
-- (the available credentials cannot read it). It is the schema the API reads
-- and the schema integration tests create. Do not apply it to a database the
-- worker already owns; this service does not migrate production.

CREATE TABLE camera_status (
    camera_id    text PRIMARY KEY,
    status       text NOT NULL,
    last_seen_at timestamptz,
    updated_at   timestamptz NOT NULL DEFAULT now()
);

CREATE TABLE events (
    id          bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    camera_id   text NOT NULL,
    label       text NOT NULL,
    confidence  double precision,
    started_at  timestamptz NOT NULL,
    ended_at    timestamptz,
    created_at  timestamptz NOT NULL DEFAULT now()
);

CREATE INDEX events_started_at_idx
    ON events (started_at DESC, id DESC);

CREATE INDEX events_camera_started_idx
    ON events (camera_id, started_at DESC);
