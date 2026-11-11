-- Allow the API role to delete vision events. Safe to run more than once.
-- events belongs to the worker migrations, so this grant is applied only when
-- api_role exists and the current role owns events or is a superuser.
-- Otherwise the owner of events must run:
--   GRANT DELETE ON TABLE events TO <API_ROLE>;
-- event_corrections.event_id references events with ON DELETE CASCADE, so the
-- correction row goes away with the event. No worker-repo migration is required.

DO $$
DECLARE
    api_name text := 'api_role';
    can_grant boolean;
BEGIN
    IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = api_name) THEN
        RETURN;
    END IF;

    IF to_regclass('public.events') IS NULL THEN
        RETURN;
    END IF;

    SELECT c.relowner = r.oid OR r.rolsuper
      INTO can_grant
      FROM pg_class c
      JOIN pg_roles r ON r.rolname = current_user
     WHERE c.oid = 'public.events'::regclass;

    IF can_grant THEN
        EXECUTE format('GRANT DELETE ON TABLE public.events TO %I', api_name);
    END IF;
END
$$;
