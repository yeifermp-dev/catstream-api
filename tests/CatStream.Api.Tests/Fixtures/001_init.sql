-- Vendored from the vision worker migration migrations/001_init.sql
-- (applied at worker startup and by `python -m catstream_vision migrate`).
-- events_cat_check uses the placeholders CatA and CatB. Real cat names are
-- not stored in this repository. The API does not apply this file in production.

-- Initial CatStream schema. Applied idempotently at worker startup and by
-- `python -m catstream_vision migrate`. A later C# API can map these tables
-- with EF Core; names are snake_case and timestamps are UTC timestamptz.

CREATE TABLE IF NOT EXISTS cameras (
    id text PRIMARY KEY,
    name text NOT NULL,
    location text NOT NULL,
    created_at timestamptz NOT NULL DEFAULT now(),
    updated_at timestamptz NOT NULL DEFAULT now()
);

COMMENT ON TABLE cameras IS 'One row per configured camera. cam1 is the food bowl, cam2 is the water bowl.';
COMMENT ON COLUMN cameras.location IS 'Bowl the camera watches, for example "water bowl" or "food bowl".';

CREATE TABLE IF NOT EXISTS events (
    id uuid PRIMARY KEY,
    camera_id text NOT NULL REFERENCES cameras (id) ON UPDATE CASCADE,
    cat text NOT NULL,
    activity text NOT NULL,
    started_at timestamptz NOT NULL,
    ended_at timestamptz,
    duration_seconds double precision,
    confidence double precision,
    created_at timestamptz NOT NULL DEFAULT now(),
    CONSTRAINT events_cat_check CHECK (cat IN ('CatA', 'CatB')),
    CONSTRAINT events_activity_check CHECK (activity IN ('eating', 'drinking')),
    CONSTRAINT events_confidence_check CHECK (
        confidence IS NULL OR (confidence >= 0 AND confidence <= 1)
    ),
    CONSTRAINT events_duration_check CHECK (
        duration_seconds IS NULL OR duration_seconds >= 0
    ),
    CONSTRAINT events_end_after_start_check CHECK (
        ended_at IS NULL OR ended_at >= started_at
    )
);

COMMENT ON TABLE events IS 'One row per eating or drinking session. ended_at is null while it is open.';
COMMENT ON COLUMN events.activity IS 'eating on the food bowl, drinking on the water bowl.';
COMMENT ON COLUMN events.confidence IS 'Model confidence of the frame that opened the session.';

CREATE INDEX IF NOT EXISTS events_camera_started_idx
    ON events (camera_id, started_at DESC);

CREATE INDEX IF NOT EXISTS events_cat_started_idx
    ON events (cat, started_at DESC);

CREATE INDEX IF NOT EXISTS events_open_idx
    ON events (camera_id, started_at DESC)
    WHERE ended_at IS NULL;

CREATE TABLE IF NOT EXISTS camera_status (
    camera_id text PRIMARY KEY REFERENCES cameras (id) ON UPDATE CASCADE,
    connected boolean NOT NULL,
    fps double precision NOT NULL,
    mode text NOT NULL,
    model_loaded boolean NOT NULL,
    updated_at timestamptz NOT NULL,
    CONSTRAINT camera_status_fps_check CHECK (fps >= 0)
);

COMMENT ON TABLE camera_status IS 'Latest heartbeat per camera. Updated in place so the table stays small.';
