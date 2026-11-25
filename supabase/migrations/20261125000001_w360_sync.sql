-- =============================================================================
-- WeighT360Pro (MRF Weighment) cloud sync – schema "w360"
--
-- SAFE TO RUN NEXT TO THE LIVE WSMS DATABASE:
--   * Everything is created in the separate schema "w360" plus four functions
--     named public.w360_* (the only way PostgREST exposes them without changing
--     the project's "exposed schemas" setting).
--   * Nothing in the existing "public" WSMS tables is created, altered or dropped.
--   * Idempotent: safe to run again (IF NOT EXISTS / CREATE OR REPLACE).
--
-- SECURITY MODEL
--   * Desktop installations sign in to Supabase Auth with their own account whose
--     app_metadata carries client_id, site_id, installation_id and role='installation'
--     (set by a Super Admin – see supabase/admin/README.md). The service_role key is
--     never used by the desktop app.
--   * Tables have RLS enabled and NO policies for anon/authenticated, so they cannot
--     be read or written directly through the API. All access goes through the
--     SECURITY DEFINER functions below, which take the tenant from the verified JWT
--     (never from the request body) and reject anything for another client.
-- =============================================================================

create schema if not exists w360;
revoke all on schema w360 from public, anon, authenticated;

-- One row per synced record (weighment, slip print, master, configuration, audit entry …).
-- The payload is the record's full JSON snapshot at that revision.
create table if not exists w360.documents (
    client_id        uuid        not null,
    entity_type      text        not null check (char_length(entity_type) between 1 and 64),
    entity_id        uuid        not null,
    revision         integer     not null check (revision >= 0),
    site_id          uuid        null,
    installation_id  uuid        not null,
    payload          jsonb       not null,
    payload_hash     text        not null,
    received_at      timestamptz not null default now(),
    primary key (client_id, entity_type, entity_id)
);
create index if not exists documents_client_type_received on w360.documents (client_id, entity_type, received_at desc);

-- Every version that was replaced is kept (verified data is never silently overwritten).
create table if not exists w360.document_history (
    id               bigserial   primary key,
    client_id        uuid        not null,
    entity_type      text        not null,
    entity_id        uuid        not null,
    revision         integer     not null,
    installation_id  uuid        not null,
    payload          jsonb       not null,
    replaced_at      timestamptz not null default now()
);
create index if not exists document_history_entity on w360.document_history (client_id, entity_type, entity_id);

-- Incoming versions that conflicted with what the cloud already holds: kept for review.
create table if not exists w360.conflicts (
    id                 bigserial   primary key,
    client_id          uuid        not null,
    entity_type        text        not null,
    entity_id          uuid        not null,
    existing_revision  integer     not null,
    incoming_revision  integer     not null,
    installation_id    uuid        not null,
    incoming_payload   jsonb       not null,
    detected_at        timestamptz not null default now(),
    resolved_at        timestamptz null,
    resolved_by        uuid        null,
    resolution_note    text        null
);
create index if not exists conflicts_open on w360.conflicts (client_id) where resolved_at is null;

-- Last contact per installation, for central sync monitoring.
create table if not exists w360.installation_heartbeats (
    installation_id  uuid        primary key,
    client_id        uuid        not null,
    site_id          uuid        null,
    last_seen_at     timestamptz not null default now(),
    pending_count    integer     not null default 0,
    app_version      text        null
);

alter table w360.documents              enable row level security;
alter table w360.document_history       enable row level security;
alter table w360.conflicts              enable row level security;
alter table w360.installation_heartbeats enable row level security;
-- No policies on purpose: direct table access through the API is denied.

-- -----------------------------------------------------------------------------
-- Claims of the calling installation, from the verified JWT.
-- -----------------------------------------------------------------------------
create or replace function w360.caller()
returns table (client_id uuid, site_id uuid, installation_id uuid)
language plpgsql stable security definer set search_path = '' as $$
declare
    meta jsonb := coalesce(auth.jwt() -> 'app_metadata', '{}'::jsonb);
begin
    if meta ->> 'role' is distinct from 'installation'
       or meta ->> 'client_id' is null
       or meta ->> 'installation_id' is null then
        raise exception 'not an authorised installation' using errcode = '42501';
    end if;
    return query select (meta ->> 'client_id')::uuid,
                        nullif(meta ->> 'site_id', '')::uuid,
                        (meta ->> 'installation_id')::uuid;
end $$;

-- -----------------------------------------------------------------------------
-- Upload a batch. Each item: {client_id, entity_type, entity_id, revision, site_id,
-- payload, payload_hash}. Returns one result per item:
--   applied   – stored (new, or a higher revision; the old version goes to history)
--   duplicate – the same revision and content is already stored (idempotent retry)
--   conflict  – the cloud holds the same or a newer revision with different content;
--               nothing overwritten, incoming version kept in w360.conflicts
--   rejected  – not allowed (other client, malformed item)
-- -----------------------------------------------------------------------------
create or replace function public.w360_sync_upsert(p_items jsonb)
returns table (entity_type text, entity_id uuid, revision integer, status text, detail text)
language plpgsql volatile security definer set search_path = '' as $$
declare
    me        record;
    item      jsonb;
    v_type    text;
    v_id      uuid;
    v_rev     integer;
    v_hash    text;
    existing  w360.documents%rowtype;
begin
    select * into me from w360.caller();

    if jsonb_typeof(p_items) is distinct from 'array' or jsonb_array_length(p_items) > 500 then
        raise exception 'p_items must be an array of at most 500 items' using errcode = '22023';
    end if;

    for item in select * from jsonb_array_elements(p_items) loop
        v_type := item ->> 'entity_type';
        v_id   := (item ->> 'entity_id')::uuid;
        v_rev  := (item ->> 'revision')::integer;
        v_hash := item ->> 'payload_hash';

        if (item ->> 'client_id')::uuid is distinct from me.client_id then
            entity_type := v_type; entity_id := v_id; revision := v_rev;
            status := 'rejected'; detail := 'client mismatch';
            return next; continue;
        end if;

        if v_type is null or v_id is null or v_rev is null or v_hash is null or item -> 'payload' is null then
            entity_type := v_type; entity_id := v_id; revision := v_rev;
            status := 'rejected'; detail := 'malformed item';
            return next; continue;
        end if;

        select * into existing from w360.documents d
         where d.client_id = me.client_id and d.entity_type = v_type and d.entity_id = v_id
         for update;

        if not found then
            insert into w360.documents (client_id, entity_type, entity_id, revision, site_id, installation_id, payload, payload_hash)
            values (me.client_id, v_type, v_id, v_rev, nullif(item ->> 'site_id', '')::uuid, me.installation_id, item -> 'payload', v_hash);
            status := 'applied'; detail := null;
        elsif existing.revision = v_rev and existing.payload_hash = v_hash then
            status := 'duplicate'; detail := null;
        elsif v_rev > existing.revision then
            insert into w360.document_history (client_id, entity_type, entity_id, revision, installation_id, payload)
            values (existing.client_id, existing.entity_type, existing.entity_id, existing.revision, existing.installation_id, existing.payload);
            update w360.documents d
               set revision = v_rev, site_id = nullif(item ->> 'site_id', '')::uuid, installation_id = me.installation_id,
                   payload = item -> 'payload', payload_hash = v_hash, received_at = now()
             where d.client_id = me.client_id and d.entity_type = v_type and d.entity_id = v_id;
            status := 'applied'; detail := null;
        else
            insert into w360.conflicts (client_id, entity_type, entity_id, existing_revision, incoming_revision, installation_id, incoming_payload)
            values (me.client_id, v_type, v_id, existing.revision, v_rev, me.installation_id, item -> 'payload');
            status := 'conflict'; detail := format('cloud has revision %s', existing.revision);
        end if;

        entity_type := v_type; entity_id := v_id; revision := v_rev;
        return next;
    end loop;
end $$;

-- -----------------------------------------------------------------------------
-- Configuration distribution: the client's configuration profile if the cloud holds a
-- newer revision than the caller's.
-- -----------------------------------------------------------------------------
create or replace function public.w360_pull_configuration(p_known_revision integer)
returns table (revision integer, payload jsonb)
language plpgsql stable security definer set search_path = '' as $$
declare
    me record;
begin
    select * into me from w360.caller();
    return query
        select d.revision, d.payload
          from w360.documents d
         where d.client_id = me.client_id
           and d.entity_type = 'client_configuration'
           and d.entity_id = me.client_id
           and d.revision > coalesce(p_known_revision, 0);
end $$;

-- Heartbeat for monitoring (last contact, pending queue size).
create or replace function public.w360_heartbeat(p_pending_count integer, p_app_version text)
returns timestamptz
language plpgsql volatile security definer set search_path = '' as $$
declare
    me record;
begin
    select * into me from w360.caller();
    insert into w360.installation_heartbeats (installation_id, client_id, site_id, last_seen_at, pending_count, app_version)
    values (me.installation_id, me.client_id, me.site_id, now(), greatest(coalesce(p_pending_count, 0), 0), left(p_app_version, 40))
    on conflict (installation_id) do update
       set last_seen_at = now(), pending_count = excluded.pending_count, app_version = excluded.app_version,
           client_id = excluded.client_id, site_id = excluded.site_id;
    return now();
end $$;

-- Only signed-in users may call the functions (and the functions check the role claim).
revoke all on function public.w360_sync_upsert(jsonb) from public, anon;
revoke all on function public.w360_pull_configuration(integer) from public, anon;
revoke all on function public.w360_heartbeat(integer, text) from public, anon;
revoke all on function w360.caller() from public, anon, authenticated;
grant execute on function public.w360_sync_upsert(jsonb) to authenticated;
grant execute on function public.w360_pull_configuration(integer) to authenticated;
grant execute on function public.w360_heartbeat(integer, text) to authenticated;
