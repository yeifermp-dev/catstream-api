-- API-owned push storage. The vision worker does not create or read these tables.
-- Safe to run more than once.

CREATE TABLE IF NOT EXISTS push_tokens (
    token text PRIMARY KEY,
    platform text NOT NULL,
    created_at timestamptz NOT NULL DEFAULT now(),
    last_seen_at timestamptz NOT NULL DEFAULT now(),
    disabled_at timestamptz,
    CONSTRAINT push_tokens_platform_check CHECK (platform IN ('ios', 'android')),
    CONSTRAINT push_tokens_token_length_check CHECK (char_length(token) BETWEEN 8 AND 256)
);

CREATE TABLE IF NOT EXISTS push_state (
    id integer PRIMARY KEY,
    initialized boolean NOT NULL DEFAULT false,
    cursor_at timestamptz,
    cursor_id uuid,
    CONSTRAINT push_state_singleton CHECK (id = 1)
);

INSERT INTO push_state (id, initialized)
VALUES (1, false)
ON CONFLICT (id) DO NOTHING;

CREATE TABLE IF NOT EXISTS push_sent (
    event_id uuid PRIMARY KEY,
    cat text NOT NULL,
    sent_at timestamptz NOT NULL
);

CREATE INDEX IF NOT EXISTS push_sent_cat_sent_idx
    ON push_sent (cat, sent_at DESC);

CREATE TABLE IF NOT EXISTS push_tickets (
    ticket_id text PRIMARY KEY,
    token text NOT NULL,
    created_at timestamptz NOT NULL DEFAULT now()
);

CREATE INDEX IF NOT EXISTS push_tickets_created_idx
    ON push_tickets (created_at);
