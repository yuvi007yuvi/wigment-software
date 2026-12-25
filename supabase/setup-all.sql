-- WeighT360Pro: complete cloud setup. Paste ALL of this into Supabase SQL Editor and press Run.
-- Safe to run more than once. Generated from the files in supabase/migrations.

-- ===== migrations/20261125000001_w360_sync.sql =====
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

-- ===== migrations/20261126000001_w360_enrollment.sql =====
-- =============================================================================
-- Self-registration of desktop installations with a one-time code.
--
-- A Super Admin creates a code (SQL Editor):   select w360.new_enrollment_code();
-- optionally bound to an existing client:      select w360.new_enrollment_code('<client uuid>');
-- The PC signs in with its own Supabase Auth account and calls w360_enroll with the
-- code and its local ids; the function writes them into that account's app_metadata.
--
-- Safety: a code works once and expires (default 7 days). A code not bound to a client
-- can only register a client id the cloud has never seen, so nobody can join another
-- client's data with it. Already-registered accounts cannot be re-pointed.
-- =============================================================================

create table if not exists w360.enrollment_codes (
    code         text        primary key,
    client_id    uuid        null,
    created_at   timestamptz not null default now(),
    expires_at   timestamptz not null default now() + interval '7 days',
    used_at      timestamptz null,
    used_by      uuid        null,
    installation_id uuid     null
);
alter table w360.enrollment_codes enable row level security;

create or replace function w360.new_enrollment_code(p_client_id uuid default null, p_valid interval default interval '7 days')
returns text
language plpgsql volatile security definer set search_path = '' as $$
declare
    v_code text := upper(substr(replace(gen_random_uuid()::text, '-', ''), 1, 4) || '-' || substr(replace(gen_random_uuid()::text, '-', ''), 1, 4) || '-' || substr(replace(gen_random_uuid()::text, '-', ''), 1, 4));
begin
    insert into w360.enrollment_codes (code, client_id, expires_at) values (v_code, p_client_id, now() + p_valid);
    return v_code;
end $$;
revoke all on function w360.new_enrollment_code(uuid, interval) from public, anon, authenticated;

create or replace function public.w360_enroll(p_code text, p_client_id uuid, p_site_id uuid, p_installation_id uuid)
returns text
language plpgsql volatile security definer set search_path = '' as $$
declare
    v_uid  uuid := auth.uid();
    v_meta jsonb;
    v_row  w360.enrollment_codes%rowtype;
begin
    if v_uid is null then
        raise exception 'sign in first' using errcode = '42501';
    end if;
    if p_client_id is null or p_site_id is null or p_installation_id is null then
        raise exception 'client, site and installation ids are required' using errcode = '22023';
    end if;

    select coalesce(raw_app_meta_data, '{}'::jsonb) into v_meta from auth.users where id = v_uid;

    -- Already registered: same ids is fine (repeat), different ids is refused.
    if v_meta ->> 'role' = 'installation' then
        if v_meta ->> 'client_id' = p_client_id::text and v_meta ->> 'site_id' = p_site_id::text
           and v_meta ->> 'installation_id' = p_installation_id::text then
            return 'already registered';
        end if;
        raise exception 'this cloud account is already registered to another installation' using errcode = '42501';
    end if;

    select * into v_row from w360.enrollment_codes where code = upper(trim(p_code)) for update;
    if not found or v_row.used_at is not null or v_row.expires_at < now() then
        raise exception 'registration code is invalid, used or expired' using errcode = '42501';
    end if;

    if v_row.client_id is not null and v_row.client_id <> p_client_id then
        raise exception 'registration code belongs to another client' using errcode = '42501';
    end if;

    if v_row.client_id is null and (
           exists (select 1 from w360.documents d where d.client_id = p_client_id)
        or exists (select 1 from auth.users u where u.raw_app_meta_data ->> 'client_id' = p_client_id::text)) then
        raise exception 'this client is already in the cloud; ask for a code bound to it' using errcode = '42501';
    end if;

    update auth.users
       set raw_app_meta_data = coalesce(raw_app_meta_data, '{}'::jsonb) || jsonb_build_object(
               'role', 'installation',
               'client_id', p_client_id,
               'site_id', p_site_id,
               'installation_id', p_installation_id)
     where id = v_uid;

    update w360.enrollment_codes set used_at = now(), used_by = v_uid, installation_id = p_installation_id
     where code = v_row.code;
    return 'registered';
end $$;

revoke all on function public.w360_enroll(text, uuid, uuid, uuid) from public, anon;
grant execute on function public.w360_enroll(text, uuid, uuid, uuid) to authenticated;

-- ===== migrations/20261130000001_w360_superadmin.sql =====
-- =============================================================================
-- Super Admin console: read everything, issue registration codes, push configuration.
--
-- Safe to run next to the live WSMS database (new functions only, schema "w360"/public.w360_*),
-- and safe to run again.
--
-- SECURITY MODEL
--   * A Super Admin is a Supabase Auth user whose app_metadata has role = 'superadmin'.
--     app_metadata can only be changed by a project admin (SQL editor / dashboard), never by
--     the user. See supabase/admin/README.md, "Super Admin web console".
--   * Every function below starts with w360.require_superadmin(); an installation's own login
--     (role = 'installation') or any other user is refused. Tables stay closed to the API.
--   * The desktop app never gets these rights.
-- =============================================================================

create or replace function w360.require_superadmin()
returns void
language plpgsql stable security definer set search_path = '' as $$
begin
    if coalesce(auth.jwt() -> 'app_metadata' ->> 'role', '') is distinct from 'superadmin' then
        raise exception 'super admin only' using errcode = '42501';
    end if;
end $$;
revoke all on function w360.require_superadmin() from public, anon, authenticated;

-- One row per client with headline numbers.
create or replace function public.w360_admin_clients()
returns table (
    client_id uuid, code text, name text, status text, license jsonb,
    sites bigint, installations bigint, users bigint,
    weighments bigint, last_weighment_at timestamptz, last_seen_at timestamptz, open_conflicts bigint)
language plpgsql stable security definer set search_path = '' as $$
begin
    perform w360.require_superadmin();
    return query
    with ids as (
        select d.client_id from w360.documents d group by d.client_id
        union select h.client_id from w360.installation_heartbeats h
    )
    select i.client_id,
           c.payload ->> 'code',
           c.payload ->> 'name',
           c.payload ->> 'status',
           c.payload -> 'license',
           (select count(*) from w360.documents d where d.client_id = i.client_id and d.entity_type = 'site'),
           (select count(*) from w360.documents d where d.client_id = i.client_id and d.entity_type = 'installation'),
           (select count(*) from w360.documents d where d.client_id = i.client_id and d.entity_type = 'user'),
           (select count(*) from w360.documents d where d.client_id = i.client_id and d.entity_type = 'weighment_transaction'),
           (select max(d.received_at) from w360.documents d where d.client_id = i.client_id and d.entity_type = 'weighment_transaction'),
           (select max(h.last_seen_at) from w360.installation_heartbeats h where h.client_id = i.client_id),
           (select count(*) from w360.conflicts k where k.client_id = i.client_id and k.resolved_at is null)
      from ids i
      left join w360.documents c on c.client_id = i.client_id and c.entity_type = 'client' and c.entity_id = i.client_id
     order by 3 nulls last, 1;
end $$;

-- Every PC (installation) with its last contact, queue size and version.
create or replace function public.w360_admin_installations(p_client_id uuid default null)
returns table (
    installation_id uuid, client_id uuid, client_name text, site_id uuid, site_name text,
    code text, machine_name text, status text,
    last_seen_at timestamptz, pending_count integer, app_version text)
language plpgsql stable security definer set search_path = '' as $$
begin
    perform w360.require_superadmin();
    return query
    select coalesce(h.installation_id, d.entity_id),
           coalesce(h.client_id, d.client_id),
           c.payload ->> 'name',
           coalesce(h.site_id, d.site_id),
           s.payload ->> 'name',
           d.payload ->> 'code',
           d.payload ->> 'machineName',
           d.payload ->> 'status',
           h.last_seen_at, h.pending_count, h.app_version
      from w360.installation_heartbeats h
      full join (select * from w360.documents where entity_type = 'installation') d on d.entity_id = h.installation_id
      left join w360.documents c on c.client_id = coalesce(h.client_id, d.client_id) and c.entity_type = 'client' and c.entity_id = coalesce(h.client_id, d.client_id)
      left join w360.documents s on s.client_id = coalesce(h.client_id, d.client_id) and s.entity_type = 'site' and s.entity_id = coalesce(h.site_id, d.site_id)
     where p_client_id is null or coalesce(h.client_id, d.client_id) = p_client_id
     order by h.last_seen_at desc nulls last;
end $$;

-- Record counts per type for a client.
create or replace function public.w360_admin_counts(p_client_id uuid)
returns table (entity_type text, total bigint)
language plpgsql stable security definer set search_path = '' as $$
begin
    perform w360.require_superadmin();
    return query
    select d.entity_type, count(*) from w360.documents d where d.client_id = p_client_id group by d.entity_type order by 1;
end $$;

-- A page of records of one type (weighments, slips, vehicles, materials, users, audit ...).
-- p_search matches anywhere in the record's JSON text (vehicle number, slip number, name ...).
create or replace function public.w360_admin_documents(
    p_client_id uuid, p_entity_type text, p_search text default null, p_limit integer default 50, p_offset integer default 0)
returns table (entity_id uuid, revision integer, site_id uuid, installation_id uuid, payload jsonb, received_at timestamptz, total bigint)
language plpgsql stable security definer set search_path = '' as $$
begin
    perform w360.require_superadmin();
    return query
    select d.entity_id, d.revision, d.site_id, d.installation_id, d.payload, d.received_at, count(*) over ()
      from w360.documents d
     where d.client_id = p_client_id
       and d.entity_type = p_entity_type
       and (nullif(trim(p_search), '') is null or d.payload::text ilike '%' || trim(p_search) || '%')
     order by d.received_at desc
     limit least(greatest(coalesce(p_limit, 50), 1), 500)
     offset greatest(coalesce(p_offset, 0), 0);
end $$;

-- Open sync conflicts (nothing is ever silently overwritten; review them here).
create or replace function public.w360_admin_conflicts(p_client_id uuid default null)
returns table (id bigint, client_id uuid, entity_type text, entity_id uuid, existing_revision integer, incoming_revision integer, installation_id uuid, detected_at timestamptz)
language plpgsql stable security definer set search_path = '' as $$
begin
    perform w360.require_superadmin();
    return query
    select k.id, k.client_id, k.entity_type, k.entity_id, k.existing_revision, k.incoming_revision, k.installation_id, k.detected_at
      from w360.conflicts k
     where k.resolved_at is null and (p_client_id is null or k.client_id = p_client_id)
     order by k.detected_at desc limit 200;
end $$;

-- One-time registration code for a new PC. With a client id the PC joins that client;
-- without, it registers a brand-new client.
create or replace function public.w360_admin_new_code(p_client_id uuid default null)
returns text
language plpgsql volatile security definer set search_path = '' as $$
begin
    perform w360.require_superadmin();
    return w360.new_enrollment_code(p_client_id);
end $$;

-- The client's configuration profile as the cloud holds it (roles, security, weighing rules ...).
create or replace function public.w360_admin_get_configuration(p_client_id uuid)
returns table (revision integer, payload jsonb, received_at timestamptz)
language plpgsql stable security definer set search_path = '' as $$
begin
    perform w360.require_superadmin();
    return query
    select d.revision, d.payload, d.received_at from w360.documents d
     where d.client_id = p_client_id and d.entity_type = 'client_configuration' and d.entity_id = p_client_id;
end $$;

-- Publishes a new configuration revision. Every PC of the client pulls it at its next sync
-- (roles and permissions, custom roles, weighing rules ...). The previous version is kept in
-- w360.document_history. A PC with unsynced local configuration changes raises a conflict instead
-- of being overwritten.
create or replace function public.w360_admin_put_configuration(p_client_id uuid, p_payload jsonb)
returns integer
language plpgsql volatile security definer set search_path = '' as $$
declare
    cur w360.documents%rowtype;
    v_rev integer;
    v_zero constant uuid := '00000000-0000-0000-0000-000000000000';
begin
    perform w360.require_superadmin();
    if jsonb_typeof(p_payload) is distinct from 'object' or (p_payload -> 'schemaVersion') is null then
        raise exception 'not a configuration document (schemaVersion missing)' using errcode = '22023';
    end if;

    select * into cur from w360.documents
     where client_id = p_client_id and entity_type = 'client_configuration' and entity_id = p_client_id for update;
    v_rev := coalesce(cur.revision, 0) + 1;

    if found then
        insert into w360.document_history (client_id, entity_type, entity_id, revision, installation_id, payload)
        values (cur.client_id, cur.entity_type, cur.entity_id, cur.revision, cur.installation_id, cur.payload);
    end if;

    insert into w360.documents (client_id, entity_type, entity_id, revision, site_id, installation_id, payload, payload_hash)
    values (p_client_id, 'client_configuration', p_client_id, v_rev, null, v_zero,
            jsonb_set(p_payload, '{revision}', to_jsonb(v_rev)), md5(p_payload::text))
    on conflict (client_id, entity_type, entity_id) do update
       set revision = excluded.revision, payload = excluded.payload, payload_hash = excluded.payload_hash,
           installation_id = excluded.installation_id, received_at = now();
    return v_rev;
end $$;

do $$
declare f text;
begin
    foreach f in array array[
        'w360_admin_clients()', 'w360_admin_installations(uuid)', 'w360_admin_counts(uuid)',
        'w360_admin_documents(uuid,text,text,integer,integer)', 'w360_admin_conflicts(uuid)',
        'w360_admin_new_code(uuid)', 'w360_admin_get_configuration(uuid)', 'w360_admin_put_configuration(uuid,jsonb)']
    loop
        execute format('revoke all on function public.%s from public, anon', f);
        execute format('grant execute on function public.%s to authenticated', f);
    end loop;
end $$;

-- ===== migrations/20261130000002_w360_user_commands.sql =====
-- =============================================================================
-- Super Admin user requests: create a user, reset a password, activate/deactivate,
-- on a specific PC, from the web console.
--
-- Flow: the Super Admin queues a request (w360_admin_queue_command). The PC fetches its
-- pending requests at each sync (w360_pull_commands), applies them locally (the PC hashes
-- the password; the cloud never stores a hash) and reports back (w360_ack_command).
-- Safe next to the live WSMS database: new table and functions only; safe to run again.
--
-- PASSWORDS: a temporary password sits in the request payload only until the PC
-- acknowledges it (or the Super Admin cancels the request), then it is removed. The user
-- must change it at their first sign-in. The Super Admin list never returns passwords.
-- Run 20261130000001_w360_superadmin.sql first (it defines w360.require_superadmin()).
-- =============================================================================

create table if not exists w360.user_commands (
    id               uuid        primary key default gen_random_uuid(),
    client_id        uuid        not null,
    installation_id  uuid        not null,
    kind             text        not null check (kind in ('create_user', 'reset_password', 'set_active')),
    payload          jsonb       not null,
    status           text        not null default 'pending' check (status in ('pending', 'done', 'failed', 'cancelled')),
    detail           text        null,
    created_at       timestamptz not null default now(),
    created_by       uuid        null,
    done_at          timestamptz null
);
create index if not exists user_commands_pending on w360.user_commands (installation_id) where status = 'pending';
create index if not exists user_commands_client on w360.user_commands (client_id, created_at desc);
alter table w360.user_commands enable row level security;
-- No policies: direct API access is denied; only the functions below.

-- ---- Super Admin: queue, list, cancel -----------------------------------------------------
create or replace function public.w360_admin_queue_command(p_client_id uuid, p_installation_id uuid, p_kind text, p_payload jsonb)
returns uuid
language plpgsql volatile security definer set search_path = '' as $$
declare
    v_id uuid;
    v_user text := lower(coalesce(p_payload ->> 'username', ''));
begin
    perform w360.require_superadmin();

    if p_kind not in ('create_user', 'reset_password', 'set_active') then
        raise exception 'unknown request type' using errcode = '22023';
    end if;
    if v_user !~ '^[a-z0-9._-]{3,32}$' then
        raise exception 'username must be 3-32 letters, digits, dot, underscore or dash' using errcode = '22023';
    end if;
    if p_kind in ('create_user', 'reset_password') and char_length(coalesce(p_payload ->> 'password', '')) < 8 then
        raise exception 'a temporary password of at least 8 characters is required' using errcode = '22023';
    end if;
    if p_kind = 'set_active' and jsonb_typeof(p_payload -> 'active') is distinct from 'boolean' then
        raise exception 'active must be true or false' using errcode = '22023';
    end if;
    if not exists (select 1 from w360.documents d where d.client_id = p_client_id and d.entity_type = 'installation' and d.entity_id = p_installation_id)
       and not exists (select 1 from w360.installation_heartbeats h where h.client_id = p_client_id and h.installation_id = p_installation_id) then
        raise exception 'that PC is not registered to this company' using errcode = '22023';
    end if;

    -- Keep only the fields the PC understands.
    insert into w360.user_commands (client_id, installation_id, kind, payload, created_by)
    values (p_client_id, p_installation_id, p_kind,
            jsonb_strip_nulls(jsonb_build_object(
                'username', v_user,
                'displayName', left(p_payload ->> 'displayName', 100),
                'role', p_payload ->> 'role',
                'customRoleId', p_payload ->> 'customRoleId',
                'password', p_payload ->> 'password',
                'active', p_payload -> 'active')),
            auth.uid())
    returning id into v_id;
    return v_id;
end $$;

create or replace function public.w360_admin_commands(p_client_id uuid default null)
returns table (id uuid, client_id uuid, installation_id uuid, kind text, status text, detail text, payload jsonb, created_at timestamptz, done_at timestamptz)
language plpgsql stable security definer set search_path = '' as $$
begin
    perform w360.require_superadmin();
    return query
    select c.id, c.client_id, c.installation_id, c.kind, c.status, c.detail, c.payload - 'password', c.created_at, c.done_at
      from w360.user_commands c
     where p_client_id is null or c.client_id = p_client_id
     order by c.created_at desc limit 200;
end $$;

create or replace function public.w360_admin_cancel_command(p_id uuid)
returns void
language plpgsql volatile security definer set search_path = '' as $$
begin
    perform w360.require_superadmin();
    update w360.user_commands
       set status = 'cancelled', payload = payload - 'password', done_at = now(), detail = 'Cancelled by the Super Admin'
     where id = p_id and status = 'pending';
end $$;

-- ---- Installation (PC): fetch and acknowledge its own requests ------------------------------
create or replace function public.w360_pull_commands()
returns table (id uuid, kind text, payload jsonb)
language plpgsql stable security definer set search_path = '' as $$
declare
    me record;
begin
    select * into me from w360.caller();
    return query
    select c.id, c.kind, c.payload
      from w360.user_commands c
     where c.status = 'pending' and c.installation_id = me.installation_id and c.client_id = me.client_id
     order by c.created_at limit 20;
end $$;

create or replace function public.w360_ack_command(p_id uuid, p_ok boolean, p_detail text)
returns void
language plpgsql volatile security definer set search_path = '' as $$
declare
    me record;
begin
    select * into me from w360.caller();
    update w360.user_commands
       set status = case when p_ok then 'done' else 'failed' end,
           detail = left(coalesce(p_detail, ''), 300),
           payload = payload - 'password',
           done_at = now()
     where id = p_id and installation_id = me.installation_id and client_id = me.client_id and status = 'pending';
end $$;

revoke all on function public.w360_admin_queue_command(uuid, uuid, text, jsonb) from public, anon;
revoke all on function public.w360_admin_commands(uuid) from public, anon;
revoke all on function public.w360_admin_cancel_command(uuid) from public, anon;
revoke all on function public.w360_pull_commands() from public, anon;
revoke all on function public.w360_ack_command(uuid, boolean, text) from public, anon;
grant execute on function public.w360_admin_queue_command(uuid, uuid, text, jsonb) to authenticated;
grant execute on function public.w360_admin_commands(uuid) to authenticated;
grant execute on function public.w360_admin_cancel_command(uuid) to authenticated;
grant execute on function public.w360_pull_commands() to authenticated;
grant execute on function public.w360_ack_command(uuid, boolean, text) to authenticated;

-- ===== migrations/20261201000001_w360_master_commands.sql =====
-- =============================================================================
-- Super Admin master data: add vehicles, waste types, vehicle types, sources and
-- destinations to a company's PCs from the web console (one by one or from a sheet).
--
-- Uses the same request queue as user requests (w360.user_commands). The PC fetches its
-- requests at each sync, applies them with the same rules as the app's own import
-- (duplicates skipped, codes generated), and reports back in batches.
-- Run after 20261130000001_w360_superadmin.sql and 20261130000002_w360_user_commands.sql.
-- Safe next to the live WSMS database and safe to run again.
-- =============================================================================

-- Allow the new request kind.
alter table w360.user_commands drop constraint if exists user_commands_kind_check;
alter table w360.user_commands add constraint user_commands_kind_check
    check (kind in ('create_user', 'reset_password', 'set_active', 'create_master'));

-- Queue master records for one or more PCs of a company: every item goes to every PC listed.
-- p_items: [{"entity": "vehicle|material|vehicle_type|source|destination", ...fields}]
create or replace function public.w360_admin_queue_masters(p_client_id uuid, p_installation_ids uuid[], p_items jsonb)
returns integer
language plpgsql volatile security definer set search_path = '' as $$
declare
    v_rows integer;
begin
    perform w360.require_superadmin();

    if jsonb_typeof(p_items) is distinct from 'array' or jsonb_array_length(p_items) not between 1 and 500 then
        raise exception 'send between 1 and 500 records at a time' using errcode = '22023';
    end if;
    if p_installation_ids is null or cardinality(p_installation_ids) not between 1 and 50 then
        raise exception 'choose between 1 and 50 PCs' using errcode = '22023';
    end if;
    if exists (
        select 1 from unnest(p_installation_ids) i
         where not exists (select 1 from w360.documents d where d.client_id = p_client_id and d.entity_type = 'installation' and d.entity_id = i)
           and not exists (select 1 from w360.installation_heartbeats h where h.client_id = p_client_id and h.installation_id = i)) then
        raise exception 'a chosen PC is not registered to this company' using errcode = '22023';
    end if;
    if exists (
        select 1 from jsonb_array_elements(p_items) e
         where jsonb_typeof(e) is distinct from 'object'
            or coalesce(e ->> 'entity', '') not in ('vehicle', 'material', 'vehicle_type', 'source', 'destination')
            or coalesce(nullif(trim(case when e ->> 'entity' = 'vehicle' then e ->> 'number' else e ->> 'name' end), ''), '') = '') then
        raise exception 'every record needs a type and a vehicle number or a name' using errcode = '22023';
    end if;

    insert into w360.user_commands (client_id, installation_id, kind, payload, created_by)
    select p_client_id, i, 'create_master',
           jsonb_strip_nulls(jsonb_build_object(
               'entity', e ->> 'entity',
               'number', left(e ->> 'number', 40), 'type', left(e ->> 'type', 100),
               'driver', left(e ->> 'driver', 100), 'mobile', left(e ->> 'mobile', 40), 'owner', left(e ->> 'owner', 100),
               'tareKg', left(e ->> 'tareKg', 20), 'defaultTareKg', left(e ->> 'defaultTareKg', 20),
               'code', left(e ->> 'code', 40), 'name', left(e ->> 'name', 100), 'category', left(e ->> 'category', 100),
               'location', left(e ->> 'location', 200), 'isDefault', left(e ->> 'isDefault', 10))),
           auth.uid()
      from unnest(p_installation_ids) i cross join jsonb_array_elements(p_items) e;
    get diagnostics v_rows = row_count;
    return v_rows;
end $$;

-- Counts per PC and status of the master requests of a company.
create or replace function public.w360_admin_master_progress(p_client_id uuid)
returns table (installation_id uuid, status text, total bigint)
language plpgsql stable security definer set search_path = '' as $$
begin
    perform w360.require_superadmin();
    return query
    select c.installation_id, c.status, count(*)
      from w360.user_commands c
     where c.client_id = p_client_id and c.kind = 'create_master'
     group by c.installation_id, c.status order by 1, 2;
end $$;

-- The most recent master records a PC could not add, with the reason.
create or replace function public.w360_admin_master_failures(p_client_id uuid)
returns table (installation_id uuid, entity text, label text, detail text, done_at timestamptz)
language plpgsql stable security definer set search_path = '' as $$
begin
    perform w360.require_superadmin();
    return query
    select c.installation_id, c.payload ->> 'entity', coalesce(c.payload ->> 'number', c.payload ->> 'name'), c.detail, c.done_at
      from w360.user_commands c
     where c.client_id = p_client_id and c.kind = 'create_master' and c.status = 'failed'
     order by c.done_at desc nulls last limit 100;
end $$;

-- Cancel all master requests still waiting for a company (for a wrong upload).
create or replace function public.w360_admin_cancel_masters(p_client_id uuid)
returns integer
language plpgsql volatile security definer set search_path = '' as $$
declare
    v_rows integer;
begin
    perform w360.require_superadmin();
    update w360.user_commands
       set status = 'cancelled', done_at = now(), detail = 'Cancelled by the Super Admin'
     where client_id = p_client_id and kind = 'create_master' and status = 'pending';
    get diagnostics v_rows = row_count;
    return v_rows;
end $$;

-- The user-requests list no longer includes the (possibly thousands of) master records.
create or replace function public.w360_admin_commands(p_client_id uuid default null)
returns table (id uuid, client_id uuid, installation_id uuid, kind text, status text, detail text, payload jsonb, created_at timestamptz, done_at timestamptz)
language plpgsql stable security definer set search_path = '' as $$
begin
    perform w360.require_superadmin();
    return query
    select c.id, c.client_id, c.installation_id, c.kind, c.status, c.detail, c.payload - 'password', c.created_at, c.done_at
      from w360.user_commands c
     where c.kind <> 'create_master' and (p_client_id is null or c.client_id = p_client_id)
     order by c.created_at desc limit 200;
end $$;

-- PCs fetch up to 100 requests per call (was 20) so a sheet of records moves quickly.
create or replace function public.w360_pull_commands()
returns table (id uuid, kind text, payload jsonb)
language plpgsql stable security definer set search_path = '' as $$
declare
    me record;
begin
    select * into me from w360.caller();
    return query
    select c.id, c.kind, c.payload
      from w360.user_commands c
     where c.status = 'pending' and c.installation_id = me.installation_id and c.client_id = me.client_id
     order by c.created_at limit 100;
end $$;

-- Batch acknowledgement: p_results = [{"id": uuid, "ok": bool, "detail": text}, ...]
create or replace function public.w360_ack_commands(p_results jsonb)
returns integer
language plpgsql volatile security definer set search_path = '' as $$
declare
    me record;
    v_rows integer;
begin
    select * into me from w360.caller();
    if jsonb_typeof(p_results) is distinct from 'array' or jsonb_array_length(p_results) > 500 then
        raise exception 'p_results must be an array of at most 500 items' using errcode = '22023';
    end if;
    update w360.user_commands c
       set status = case when (r ->> 'ok')::boolean then 'done' else 'failed' end,
           detail = left(coalesce(r ->> 'detail', ''), 300),
           payload = c.payload - 'password',
           done_at = now()
      from jsonb_array_elements(p_results) r
     where c.id = (r ->> 'id')::uuid and c.installation_id = me.installation_id and c.client_id = me.client_id and c.status = 'pending';
    get diagnostics v_rows = row_count;
    return v_rows;
end $$;

do $$
declare f text;
begin
    foreach f in array array[
        'w360_admin_queue_masters(uuid,uuid[],jsonb)', 'w360_admin_master_progress(uuid)', 'w360_admin_master_failures(uuid)',
        'w360_admin_cancel_masters(uuid)', 'w360_admin_commands(uuid)', 'w360_pull_commands()', 'w360_ack_commands(jsonb)']
    loop
        execute format('revoke all on function public.%s from public, anon', f);
        execute format('grant execute on function public.%s to authenticated', f);
    end loop;
end $$;
-- Desktop PCs read the company's licence from the cloud, so a change made by the Super Admin
-- reaches them. Also makes w360_admin_set_license store the keys the desktop app writes too.

create or replace function public.w360_pull_license()
returns jsonb
language plpgsql stable security definer set search_path = '' as $$
declare
    me record;
    v jsonb;
begin
    select * into me from w360.caller();
    select d.payload -> 'license' into v
      from w360.documents d
     where d.client_id = me.client_id
       and d.entity_type = 'client'
       and d.entity_id = me.client_id;
    return v;
end $$;

grant execute on function public.w360_pull_license() to authenticated;
revoke all on function public.w360_pull_license() from public, anon;

create or replace function public.w360_admin_set_license(
  p_client_id uuid,
  p_status text,
  p_max_pcs integer,
  p_valid_until timestamptz default null
)
returns jsonb
language plpgsql
security definer
set search_path = public
as $$
declare
  v_license jsonb;
  v_max integer := greatest(coalesce(p_max_pcs, 1), 1);
begin
  perform w360.require_superadmin();

  v_license := jsonb_build_object(
    'status', lower(coalesce(nullif(trim(p_status), ''), 'active')),
    'maxPcs', v_max,
    'maxInstallations', v_max,
    'validUntil', p_valid_until
  );

  update w360.documents
     set payload = jsonb_set(payload, '{license}', v_license),
         received_at = now()
   where client_id = p_client_id
     and entity_type = 'client'
     and entity_id = p_client_id;

  return v_license;
end;
$$;

-- Super Admin: delete every slip (weighment and its print records) of one company in the cloud.
-- Audit entries, masters, users and configuration are kept. Returns how many records were removed.
create or replace function public.w360_admin_delete_slips(p_client_id uuid)
returns jsonb
language plpgsql
security definer
set search_path = public
as $$
declare
  v_weighments bigint;
  v_prints bigint;
begin
  perform w360.require_superadmin();

  select count(*) into v_weighments from w360.documents
   where client_id = p_client_id and entity_type = 'weighment_transaction';
  select count(*) into v_prints from w360.documents
   where client_id = p_client_id and entity_type = 'slip_print';

  delete from w360.documents
   where client_id = p_client_id and entity_type in ('weighment_transaction', 'slip_print');
  delete from w360.document_history
   where client_id = p_client_id and entity_type in ('weighment_transaction', 'slip_print');
  delete from w360.conflicts
   where client_id = p_client_id and entity_type in ('weighment_transaction', 'slip_print');

  return jsonb_build_object('weighments', v_weighments, 'slipPrints', v_prints);
end;
$$;

grant execute on function public.w360_admin_delete_slips(uuid) to authenticated;


-- ===== migrations/20261214000001_w360_portal.sql =====
-- =============================================================================
-- Client web portal with role-based access (RBAC).
--
--   Super Admin  -> creates a Client Admin for a company (all its locations, or chosen ones).
--   Client Admin -> creates portal users, gives each a role and chosen locations.
--   Portal user  -> sees only the entries of the locations they were given.
--
-- Roles:  client_admin  entries + slip print history + manages portal users
--         reports       entries + slip print history
--         viewer        entries (weighments) only
-- Locations: an empty site_ids list means "all locations of the company".
--
-- Every function checks the caller against w360.portal_users on each call (not only the login
-- token), so deactivating a user or changing their locations takes effect at once.
-- Portal accounts carry app_metadata role = 'portal'; they can never use the Super Admin or PC functions.
-- Safe to run again.
-- =============================================================================

create table if not exists w360.portal_users (
    user_id       uuid        primary key,
    client_id     uuid        not null,
    email         text        not null,
    display_name  text        not null default '',
    role          text        not null check (role in ('client_admin', 'reports', 'viewer')),
    site_ids      uuid[]      not null default '{}',
    active        boolean     not null default true,
    created_by    uuid        null,
    created_at    timestamptz not null default now()
);
create unique index if not exists portal_users_email on w360.portal_users (lower(email));
create index if not exists portal_users_client on w360.portal_users (client_id);
alter table w360.portal_users enable row level security;

-- ---------------------------------------------------------------- internals
create or replace function w360.portal_caller()
returns w360.portal_users
language plpgsql stable security definer set search_path = '' as $$
declare
    me w360.portal_users;
begin
    select * into me from w360.portal_users u where u.user_id = auth.uid() and u.active;
    if not found then
        raise exception 'not an active portal user' using errcode = '42501';
    end if;
    return me;
end $$;
revoke all on function w360.portal_caller() from public, anon, authenticated;

create or replace function w360.create_auth_user(p_email text, p_password text)
returns uuid
language plpgsql security definer set search_path = '' as $$
declare
    v_id uuid := gen_random_uuid();
    v_email text := lower(trim(p_email));
begin
    if v_email is null or v_email !~ '^[^@\s]+@[^@\s]+\.[^@\s]+$' then
        raise exception 'enter a valid email address';
    end if;
    if p_password is null or char_length(p_password) < 8 then
        raise exception 'the password must be at least 8 characters';
    end if;
    if exists (select 1 from auth.users u where lower(u.email) = v_email) then
        raise exception 'a login with this email already exists';
    end if;

    insert into auth.users (
        instance_id, id, aud, role, email, encrypted_password, email_confirmed_at,
        raw_app_meta_data, raw_user_meta_data, created_at, updated_at,
        confirmation_token, recovery_token, email_change_token_new, email_change)
    values (
        '00000000-0000-0000-0000-000000000000', v_id, 'authenticated', 'authenticated', v_email,
        extensions.crypt(p_password, extensions.gen_salt('bf')), now(),
        '{"provider":"email","providers":["email"],"role":"portal"}'::jsonb, '{}'::jsonb, now(), now(),
        '', '', '', '');

    insert into auth.identities (id, user_id, provider_id, identity_data, provider, last_sign_in_at, created_at, updated_at)
    values (gen_random_uuid(), v_id, v_id::text,
            jsonb_build_object('sub', v_id::text, 'email', v_email, 'email_verified', true),
            'email', now(), now(), now());
    return v_id;
end $$;
revoke all on function w360.create_auth_user(text, text) from public, anon, authenticated;

create or replace function w360.set_auth_password(p_user_id uuid, p_password text)
returns void
language plpgsql security definer set search_path = '' as $$
begin
    if p_password is null or char_length(p_password) < 8 then
        raise exception 'the password must be at least 8 characters';
    end if;
    update auth.users u
       set encrypted_password = extensions.crypt(p_password, extensions.gen_salt('bf')), updated_at = now()
     where u.id = p_user_id;
end $$;
revoke all on function w360.set_auth_password(uuid, text) from public, anon, authenticated;

-- Locations must be sites of the company. Returns the cleaned list.
create or replace function w360.portal_check_sites(p_client_id uuid, p_site_ids uuid[])
returns uuid[]
language plpgsql stable security definer set search_path = '' as $$
declare
    v_ids uuid[] := coalesce(p_site_ids, '{}');
    v_count integer;
begin
    if cardinality(v_ids) = 0 then
        return '{}';
    end if;
    select count(*) into v_count from w360.documents d
     where d.client_id = p_client_id and d.entity_type = 'site' and d.entity_id = any(v_ids);
    if v_count <> cardinality(v_ids) then
        raise exception 'one or more locations do not belong to this company';
    end if;
    return v_ids;
end $$;
revoke all on function w360.portal_check_sites(uuid, uuid[]) from public, anon, authenticated;

-- ------------------------------------------------------------ Super Admin
create or replace function public.w360_admin_portal_users(p_client_id uuid default null)
returns table (user_id uuid, client_id uuid, email text, display_name text, role text, site_ids uuid[], active boolean, created_at timestamptz)
language plpgsql stable security definer set search_path = '' as $$
begin
    perform w360.require_superadmin();
    return query
    select u.user_id, u.client_id, u.email, u.display_name, u.role, u.site_ids, u.active, u.created_at
      from w360.portal_users u
     where p_client_id is null or u.client_id = p_client_id
     order by u.created_at desc;
end $$;

create or replace function public.w360_admin_create_portal_user(
    p_client_id uuid, p_email text, p_password text, p_name text, p_role text, p_site_ids uuid[] default '{}')
returns jsonb
language plpgsql security definer set search_path = '' as $$
declare
    v_id uuid;
    v_sites uuid[];
begin
    perform w360.require_superadmin();
    if p_role not in ('client_admin', 'reports', 'viewer') then
        raise exception 'unknown role';
    end if;
    if not exists (select 1 from w360.documents d where d.client_id = p_client_id and d.entity_type = 'client') then
        raise exception 'company not found';
    end if;
    v_sites := w360.portal_check_sites(p_client_id, p_site_ids);
    v_id := w360.create_auth_user(p_email, p_password);
    insert into w360.portal_users (user_id, client_id, email, display_name, role, site_ids, created_by)
    values (v_id, p_client_id, lower(trim(p_email)), coalesce(trim(p_name), ''), p_role, v_sites, auth.uid());
    return jsonb_build_object('user_id', v_id);
end $$;

create or replace function public.w360_admin_update_portal_user(p_user_id uuid, p_name text, p_role text, p_site_ids uuid[] default '{}')
returns void
language plpgsql security definer set search_path = '' as $$
declare
    u w360.portal_users;
begin
    perform w360.require_superadmin();
    select * into u from w360.portal_users x where x.user_id = p_user_id;
    if not found then raise exception 'user not found'; end if;
    if p_role not in ('client_admin', 'reports', 'viewer') then raise exception 'unknown role'; end if;
    update w360.portal_users x
       set display_name = coalesce(trim(p_name), x.display_name), role = p_role,
           site_ids = w360.portal_check_sites(u.client_id, p_site_ids)
     where x.user_id = p_user_id;
end $$;

create or replace function public.w360_admin_set_portal_user_active(p_user_id uuid, p_active boolean)
returns void
language plpgsql security definer set search_path = '' as $$
begin
    perform w360.require_superadmin();
    update w360.portal_users x set active = coalesce(p_active, true) where x.user_id = p_user_id;
end $$;

create or replace function public.w360_admin_reset_portal_password(p_user_id uuid, p_password text)
returns void
language plpgsql security definer set search_path = '' as $$
begin
    perform w360.require_superadmin();
    if not exists (select 1 from w360.portal_users x where x.user_id = p_user_id) then raise exception 'user not found'; end if;
    perform w360.set_auth_password(p_user_id, p_password);
end $$;

-- ------------------------------------------------------------ Portal (any portal user)
create or replace function public.w360_portal_me()
returns jsonb
language plpgsql stable security definer set search_path = '' as $$
declare
    me w360.portal_users;
    v_name text;
    v_sites jsonb;
begin
    me := w360.portal_caller();
    select d.payload ->> 'name' into v_name from w360.documents d
     where d.client_id = me.client_id and d.entity_type = 'client' and d.entity_id = me.client_id;
    select coalesce(jsonb_agg(jsonb_build_object('id', d.entity_id, 'code', d.payload ->> 'code', 'name', d.payload ->> 'name') order by d.payload ->> 'name'), '[]'::jsonb)
      into v_sites
      from w360.documents d
     where d.client_id = me.client_id and d.entity_type = 'site'
       and (cardinality(me.site_ids) = 0 or d.entity_id = any(me.site_ids));
    return jsonb_build_object(
        'user_id', me.user_id, 'email', me.email, 'name', me.display_name, 'role', me.role,
        'client_id', me.client_id, 'client_name', v_name, 'all_sites', cardinality(me.site_ids) = 0, 'sites', v_sites);
end $$;

create or replace function public.w360_portal_entries(
    p_type text, p_search text default null, p_site_id uuid default null,
    p_from timestamptz default null, p_to timestamptz default null,
    p_limit integer default 50, p_offset integer default 0)
returns table (entity_id uuid, revision integer, site_id uuid, payload jsonb, received_at timestamptz, total bigint)
language plpgsql stable security definer set search_path = '' as $$
declare
    me w360.portal_users;
begin
    me := w360.portal_caller();
    if p_type = 'slip_print' then
        if me.role not in ('client_admin', 'reports') then
            raise exception 'your role cannot see slip prints' using errcode = '42501';
        end if;
    elsif p_type is distinct from 'weighment_transaction' then
        raise exception 'not allowed' using errcode = '42501';
    end if;
    return query
    select d.entity_id, d.revision, d.site_id, d.payload, d.received_at, count(*) over ()
      from w360.documents d
     where d.client_id = me.client_id
       and d.entity_type = p_type
       and (cardinality(me.site_ids) = 0 or d.site_id = any(me.site_ids))
       and (p_site_id is null or d.site_id = p_site_id)
       and (p_from is null or coalesce(nullif(d.payload ->> 'createdAtUtc', '')::timestamptz, d.received_at) >= p_from)
       and (p_to is null or coalesce(nullif(d.payload ->> 'createdAtUtc', '')::timestamptz, d.received_at) < p_to)
       and (nullif(trim(p_search), '') is null or d.payload::text ilike '%' || trim(p_search) || '%')
     order by coalesce(nullif(d.payload ->> 'createdAtUtc', '')::timestamptz, d.received_at) desc
     limit least(greatest(coalesce(p_limit, 50), 1), 500)
     offset greatest(coalesce(p_offset, 0), 0);
end $$;

-- ------------------------------------------------------------ Portal (client admin only)
create or replace function public.w360_portal_users()
returns table (user_id uuid, email text, display_name text, role text, site_ids uuid[], active boolean, created_at timestamptz)
language plpgsql stable security definer set search_path = '' as $$
declare
    me w360.portal_users;
begin
    me := w360.portal_caller();
    if me.role <> 'client_admin' then raise exception 'client admin only' using errcode = '42501'; end if;
    return query
    select u.user_id, u.email, u.display_name, u.role, u.site_ids, u.active, u.created_at
      from w360.portal_users u
     where u.client_id = me.client_id
     order by u.created_at desc;
end $$;

-- Locations a client admin may hand out: all of the company's, or only their own.
create or replace function w360.portal_scope(me w360.portal_users, p_site_ids uuid[])
returns uuid[]
language plpgsql stable security definer set search_path = '' as $$
declare
    v_ids uuid[] := w360.portal_check_sites(me.client_id, p_site_ids);
begin
    if cardinality(me.site_ids) = 0 then
        return v_ids;                       -- admin sees all locations: may grant any (empty = all)
    end if;
    if cardinality(v_ids) = 0 then
        return me.site_ids;                 -- restricted admin: "all" means all of their own
    end if;
    if exists (select 1 from unnest(v_ids) s where s <> all(me.site_ids)) then
        raise exception 'you can only give locations you have yourself';
    end if;
    return v_ids;
end $$;
revoke all on function w360.portal_scope(w360.portal_users, uuid[]) from public, anon, authenticated;

create or replace function public.w360_portal_create_user(
    p_email text, p_password text, p_name text, p_role text, p_site_ids uuid[] default '{}')
returns jsonb
language plpgsql security definer set search_path = '' as $$
declare
    me w360.portal_users;
    v_sites uuid[];
    v_id uuid;
begin
    me := w360.portal_caller();
    if me.role <> 'client_admin' then raise exception 'client admin only' using errcode = '42501'; end if;
    if p_role not in ('reports', 'viewer') then raise exception 'a client admin can create Reports or Viewer users'; end if;
    v_sites := w360.portal_scope(me, p_site_ids);
    v_id := w360.create_auth_user(p_email, p_password);
    insert into w360.portal_users (user_id, client_id, email, display_name, role, site_ids, created_by)
    values (v_id, me.client_id, lower(trim(p_email)), coalesce(trim(p_name), ''), p_role, v_sites, me.user_id);
    return jsonb_build_object('user_id', v_id);
end $$;

create or replace function public.w360_portal_update_user(p_user_id uuid, p_name text, p_role text, p_site_ids uuid[] default '{}')
returns void
language plpgsql security definer set search_path = '' as $$
declare
    me w360.portal_users;
    t w360.portal_users;
begin
    me := w360.portal_caller();
    if me.role <> 'client_admin' then raise exception 'client admin only' using errcode = '42501'; end if;
    select * into t from w360.portal_users x where x.user_id = p_user_id and x.client_id = me.client_id;
    if not found then raise exception 'user not found'; end if;
    if t.role = 'client_admin' then raise exception 'ask the Super Admin to change a client admin'; end if;
    if p_role not in ('reports', 'viewer') then raise exception 'role must be Reports or Viewer'; end if;
    update w360.portal_users x
       set display_name = coalesce(trim(p_name), x.display_name), role = p_role, site_ids = w360.portal_scope(me, p_site_ids)
     where x.user_id = p_user_id;
end $$;

create or replace function public.w360_portal_set_user_active(p_user_id uuid, p_active boolean)
returns void
language plpgsql security definer set search_path = '' as $$
declare
    me w360.portal_users;
begin
    me := w360.portal_caller();
    if me.role <> 'client_admin' then raise exception 'client admin only' using errcode = '42501'; end if;
    update w360.portal_users x set active = coalesce(p_active, true)
     where x.user_id = p_user_id and x.client_id = me.client_id and x.role <> 'client_admin';
    if not found then raise exception 'user not found'; end if;
end $$;

create or replace function public.w360_portal_reset_password(p_user_id uuid, p_password text)
returns void
language plpgsql security definer set search_path = '' as $$
declare
    me w360.portal_users;
begin
    me := w360.portal_caller();
    if me.role <> 'client_admin' then raise exception 'client admin only' using errcode = '42501'; end if;
    if not exists (select 1 from w360.portal_users x where x.user_id = p_user_id and x.client_id = me.client_id and x.role <> 'client_admin') then
        raise exception 'user not found';
    end if;
    perform w360.set_auth_password(p_user_id, p_password);
end $$;

-- ------------------------------------------------------------ Grants
do $$
declare f text;
begin
    for f in select unnest(array[
        'w360_admin_portal_users(uuid)', 'w360_admin_create_portal_user(uuid,text,text,text,text,uuid[])',
        'w360_admin_update_portal_user(uuid,text,text,uuid[])', 'w360_admin_set_portal_user_active(uuid,boolean)',
        'w360_admin_reset_portal_password(uuid,text)', 'w360_portal_me()',
        'w360_portal_entries(text,text,uuid,timestamptz,timestamptz,integer,integer)', 'w360_portal_users()',
        'w360_portal_create_user(text,text,text,text,uuid[])', 'w360_portal_update_user(uuid,text,text,uuid[])',
        'w360_portal_set_user_active(uuid,boolean)', 'w360_portal_reset_password(uuid,text)'])
    loop
        execute format('revoke all on function public.%s from public, anon', f);
        execute format('grant execute on function public.%s to authenticated', f);
    end loop;
end $$;


-- ===== migrations/20261219000001_w360_portal_write.sql =====
-- =============================================================================
-- Client portal, part 2: username login, the "Full access" role, and changes made from the web.
--
--   * A portal user now signs in with a USERNAME and a password (3-32 letters, digits . _ -).
--     Supabase Auth needs an email, so the username is turned into an internal address
--     (username@w360-portal.example.com). It is never shown and nothing is ever mailed to it.
--     Accounts made earlier with a real email keep signing in with that email.
--   * New role  full_access  (and client_admin, which already manages users) may, for the
--     locations they were given:
--         - edit a weighment slip: details and weights, with a reason
--         - delete a weighment slip, with a reason
--         - add vehicles, waste types, vehicle types, sources and destinations
--   * The PC is the owner of the slips. A web change is queued as a request for the PC that
--     holds the slip (same queue as the Super Admin's requests, w360.user_commands). The PC checks
--     the slip has not changed, applies the change with its own rules and audit trail, and sends the
--     new version back at its next sync. Only when the PC confirms a delete is the cloud copy removed.
--
-- Run after 20261214000001_w360_portal.sql. Safe next to the live WSMS database and safe to run again.
-- =============================================================================

-- ---------------------------------------------------------------- columns, roles, request kinds
alter table w360.portal_users add column if not exists username text null;
alter table w360.portal_users drop constraint if exists portal_users_role_check;
alter table w360.portal_users add constraint portal_users_role_check
    check (role in ('client_admin', 'full_access', 'reports', 'viewer'));
create unique index if not exists portal_users_username on w360.portal_users (lower(username)) where username is not null;

alter table w360.user_commands drop constraint if exists user_commands_kind_check;
alter table w360.user_commands add constraint user_commands_kind_check
    check (kind in ('create_user', 'reset_password', 'set_active', 'create_master', 'edit_weighment', 'delete_weighment'));

-- ---------------------------------------------------------------- internals
-- A normalised, valid username (raises when it is not).
create or replace function w360.portal_clean_username(p_username text)
returns text
language plpgsql immutable set search_path = '' as $$
declare
    v text := lower(trim(coalesce(p_username, '')));
begin
    if v !~ '^[a-z0-9._-]{3,32}$' then
        raise exception 'the username must be 3-32 letters, digits, dot, underscore or dash';
    end if;
    return v;
end $$;
revoke all on function w360.portal_clean_username(text) from public, anon, authenticated;

-- A caller who may change data: Full access, or Client Admin.
create or replace function w360.portal_writer()
returns w360.portal_users
language plpgsql stable security definer set search_path = '' as $$
declare
    me w360.portal_users;
begin
    me := w360.portal_caller();
    if me.role not in ('client_admin', 'full_access') then
        raise exception 'your role cannot change data' using errcode = '42501';
    end if;
    return me;
end $$;
revoke all on function w360.portal_writer() from public, anon, authenticated;

-- Removes every cloud copy of one weighment slip (the slip, its prints, their history and conflicts).
-- The audit trail is kept on purpose: it records who removed the slip, when and why.
create or replace function w360.purge_weighment(p_client_id uuid, p_weighment_id uuid)
returns void
language plpgsql security definer set search_path = '' as $$
begin
    delete from w360.documents d
     where d.client_id = p_client_id
       and ((d.entity_type = 'weighment_transaction' and d.entity_id = p_weighment_id)
         or (d.entity_type = 'slip_print' and d.payload ->> 'weighmentId' = p_weighment_id::text));
    delete from w360.document_history h
     where h.client_id = p_client_id
       and ((h.entity_type = 'weighment_transaction' and h.entity_id = p_weighment_id)
         or (h.entity_type = 'slip_print' and h.payload ->> 'weighmentId' = p_weighment_id::text));
    delete from w360.conflicts c
     where c.client_id = p_client_id
       and ((c.entity_type = 'weighment_transaction' and c.entity_id = p_weighment_id)
         or (c.entity_type = 'slip_print' and c.incoming_payload ->> 'weighmentId' = p_weighment_id::text));
end $$;
revoke all on function w360.purge_weighment(uuid, uuid) from public, anon, authenticated;

-- ---------------------------------------------------------------- Super Admin: portal users
drop function if exists public.w360_admin_portal_users(uuid);
create function public.w360_admin_portal_users(p_client_id uuid default null)
returns table (user_id uuid, client_id uuid, username text, email text, display_name text, role text, site_ids uuid[], active boolean, created_at timestamptz)
language plpgsql stable security definer set search_path = '' as $$
begin
    perform w360.require_superadmin();
    return query
    select u.user_id, u.client_id, u.username, u.email, u.display_name, u.role, u.site_ids, u.active, u.created_at
      from w360.portal_users u
     where p_client_id is null or u.client_id = p_client_id
     order by u.created_at desc;
end $$;

drop function if exists public.w360_admin_create_portal_user(uuid, text, text, text, text, uuid[]);
create function public.w360_admin_create_portal_user(
    p_client_id uuid, p_username text, p_password text, p_name text, p_role text, p_site_ids uuid[] default '{}')
returns jsonb
language plpgsql security definer set search_path = '' as $$
declare
    v_id uuid;
    v_user text;
    v_sites uuid[];
begin
    perform w360.require_superadmin();
    if p_role not in ('client_admin', 'full_access', 'reports', 'viewer') then
        raise exception 'unknown role';
    end if;
    if not exists (select 1 from w360.documents d where d.client_id = p_client_id and d.entity_type = 'client') then
        raise exception 'company not found';
    end if;
    v_user := w360.portal_clean_username(p_username);
    if exists (select 1 from w360.portal_users u where lower(u.username) = v_user) then
        raise exception 'that username is already taken';
    end if;
    v_sites := w360.portal_check_sites(p_client_id, p_site_ids);
    v_id := w360.create_auth_user(v_user || '@w360-portal.example.com', p_password);
    insert into w360.portal_users (user_id, client_id, username, email, display_name, role, site_ids, created_by)
    values (v_id, p_client_id, v_user, v_user || '@w360-portal.example.com', coalesce(trim(p_name), ''), p_role, v_sites, auth.uid());
    return jsonb_build_object('user_id', v_id, 'username', v_user);
end $$;

create or replace function public.w360_admin_update_portal_user(p_user_id uuid, p_name text, p_role text, p_site_ids uuid[] default '{}')
returns void
language plpgsql security definer set search_path = '' as $$
declare
    u w360.portal_users;
begin
    perform w360.require_superadmin();
    select * into u from w360.portal_users x where x.user_id = p_user_id;
    if not found then raise exception 'user not found'; end if;
    if p_role not in ('client_admin', 'full_access', 'reports', 'viewer') then raise exception 'unknown role'; end if;
    update w360.portal_users x
       set display_name = coalesce(trim(p_name), x.display_name), role = p_role,
           site_ids = w360.portal_check_sites(u.client_id, p_site_ids)
     where x.user_id = p_user_id;
end $$;

-- ---------------------------------------------------------------- Portal: who am I, entries
create or replace function public.w360_portal_me()
returns jsonb
language plpgsql stable security definer set search_path = '' as $$
declare
    me w360.portal_users;
    v_name text;
    v_sites jsonb;
begin
    me := w360.portal_caller();
    select d.payload ->> 'name' into v_name from w360.documents d
     where d.client_id = me.client_id and d.entity_type = 'client' and d.entity_id = me.client_id;
    select coalesce(jsonb_agg(jsonb_build_object('id', d.entity_id, 'code', d.payload ->> 'code', 'name', d.payload ->> 'name') order by d.payload ->> 'name'), '[]'::jsonb)
      into v_sites
      from w360.documents d
     where d.client_id = me.client_id and d.entity_type = 'site'
       and (cardinality(me.site_ids) = 0 or d.entity_id = any(me.site_ids));
    return jsonb_build_object(
        'user_id', me.user_id, 'username', coalesce(me.username, me.email), 'email', me.email, 'name', me.display_name, 'role', me.role,
        'client_id', me.client_id, 'client_name', v_name, 'all_sites', cardinality(me.site_ids) = 0, 'sites', v_sites,
        'can_write', me.role in ('client_admin', 'full_access'), 'can_manage_users', me.role = 'client_admin');
end $$;

drop function if exists public.w360_portal_entries(text, text, uuid, timestamptz, timestamptz, integer, integer);
create function public.w360_portal_entries(
    p_type text, p_search text default null, p_site_id uuid default null,
    p_from timestamptz default null, p_to timestamptz default null,
    p_limit integer default 50, p_offset integer default 0)
returns table (entity_id uuid, revision integer, site_id uuid, installation_id uuid, payload jsonb, received_at timestamptz, total bigint)
language plpgsql stable security definer set search_path = '' as $$
declare
    me w360.portal_users;
begin
    me := w360.portal_caller();
    if p_type = 'slip_print' then
        if me.role not in ('client_admin', 'full_access', 'reports') then
            raise exception 'your role cannot see slip prints' using errcode = '42501';
        end if;
    elsif p_type is distinct from 'weighment_transaction' then
        raise exception 'not allowed' using errcode = '42501';
    end if;
    return query
    select d.entity_id, d.revision, d.site_id, d.installation_id, d.payload, d.received_at, count(*) over ()
      from w360.documents d
     where d.client_id = me.client_id
       and d.entity_type = p_type
       and (cardinality(me.site_ids) = 0 or d.site_id = any(me.site_ids))
       and (p_site_id is null or d.site_id = p_site_id)
       and (p_from is null or coalesce(nullif(d.payload ->> 'createdAtUtc', '')::timestamptz, d.received_at) >= p_from)
       and (p_to is null or coalesce(nullif(d.payload ->> 'createdAtUtc', '')::timestamptz, d.received_at) < p_to)
       and (nullif(trim(p_search), '') is null or d.payload::text ilike '%' || trim(p_search) || '%')
     order by coalesce(nullif(d.payload ->> 'createdAtUtc', '')::timestamptz, d.received_at) desc
     limit least(greatest(coalesce(p_limit, 50), 1), 500)
     offset greatest(coalesce(p_offset, 0), 0);
end $$;

-- ---------------------------------------------------------------- Portal: users (client admin)
drop function if exists public.w360_portal_users();
create function public.w360_portal_users()
returns table (user_id uuid, username text, email text, display_name text, role text, site_ids uuid[], active boolean, created_at timestamptz)
language plpgsql stable security definer set search_path = '' as $$
declare
    me w360.portal_users;
begin
    me := w360.portal_caller();
    if me.role <> 'client_admin' then raise exception 'client admin only' using errcode = '42501'; end if;
    return query
    select u.user_id, u.username, u.email, u.display_name, u.role, u.site_ids, u.active, u.created_at
      from w360.portal_users u
     where u.client_id = me.client_id
     order by u.created_at desc;
end $$;

drop function if exists public.w360_portal_create_user(text, text, text, text, uuid[]);
create function public.w360_portal_create_user(
    p_username text, p_password text, p_name text, p_role text, p_site_ids uuid[] default '{}')
returns jsonb
language plpgsql security definer set search_path = '' as $$
declare
    me w360.portal_users;
    v_user text;
    v_sites uuid[];
    v_id uuid;
begin
    me := w360.portal_caller();
    if me.role <> 'client_admin' then raise exception 'client admin only' using errcode = '42501'; end if;
    if p_role not in ('full_access', 'reports', 'viewer') then raise exception 'choose Full access, Reports or Viewer'; end if;
    v_user := w360.portal_clean_username(p_username);
    if exists (select 1 from w360.portal_users u where lower(u.username) = v_user) then
        raise exception 'that username is already taken';
    end if;
    v_sites := w360.portal_scope(me, p_site_ids);
    v_id := w360.create_auth_user(v_user || '@w360-portal.example.com', p_password);
    insert into w360.portal_users (user_id, client_id, username, email, display_name, role, site_ids, created_by)
    values (v_id, me.client_id, v_user, v_user || '@w360-portal.example.com', coalesce(trim(p_name), ''), p_role, v_sites, me.user_id);
    return jsonb_build_object('user_id', v_id, 'username', v_user);
end $$;

create or replace function public.w360_portal_update_user(p_user_id uuid, p_name text, p_role text, p_site_ids uuid[] default '{}')
returns void
language plpgsql security definer set search_path = '' as $$
declare
    me w360.portal_users;
    t w360.portal_users;
begin
    me := w360.portal_caller();
    if me.role <> 'client_admin' then raise exception 'client admin only' using errcode = '42501'; end if;
    select * into t from w360.portal_users x where x.user_id = p_user_id and x.client_id = me.client_id;
    if not found then raise exception 'user not found'; end if;
    if t.role = 'client_admin' then raise exception 'ask the Super Admin to change a client admin'; end if;
    if p_role not in ('full_access', 'reports', 'viewer') then raise exception 'choose Full access, Reports or Viewer'; end if;
    update w360.portal_users x
       set display_name = coalesce(trim(p_name), x.display_name), role = p_role, site_ids = w360.portal_scope(me, p_site_ids)
     where x.user_id = p_user_id;
end $$;

-- ---------------------------------------------------------------- Portal: change a slip
-- The slip must be one the caller may see. Returns the id of the queued request.
create or replace function public.w360_portal_queue_slip_edit(
    p_weighment_id uuid, p_expected_revision integer, p_changes jsonb, p_reason text)
returns uuid
language plpgsql volatile security definer set search_path = '' as $$
declare
    me w360.portal_users;
    d w360.documents;
    k text;
    v_changes jsonb := '{}'::jsonb;
    v_id uuid;
begin
    me := w360.portal_writer();
    if char_length(trim(coalesce(p_reason, ''))) < 3 then
        raise exception 'enter the reason for the change';
    end if;
    if jsonb_typeof(p_changes) is distinct from 'object' then
        raise exception 'nothing to change';
    end if;

    select * into d from w360.documents x
     where x.client_id = me.client_id and x.entity_type = 'weighment_transaction' and x.entity_id = p_weighment_id;
    if not found or (cardinality(me.site_ids) > 0 and (d.site_id is null or d.site_id <> all(me.site_ids))) then
        raise exception 'slip not found';
    end if;
    if d.revision <> p_expected_revision then
        raise exception 'this slip was changed after you opened it; reload the list and try again';
    end if;
    if exists (select 1 from w360.user_commands c
                where c.client_id = me.client_id and c.kind in ('edit_weighment', 'delete_weighment')
                  and c.status = 'pending' and c.payload ->> 'weighmentId' = p_weighment_id::text) then
        raise exception 'a change for this slip is already waiting for the PC';
    end if;

    -- Keep only the fields the PC understands, with simple checks (the PC checks everything again).
    foreach k in array array['materialId', 'partyId', 'sourceId', 'destinationId'] loop
        if p_changes ? k then
            if k = 'materialId' and jsonb_typeof(p_changes -> k) = 'null' then raise exception 'the waste type cannot be empty'; end if;
            v_changes := v_changes || jsonb_build_object(k, (p_changes ->> k)::uuid);
        end if;
    end loop;
    foreach k in array array['vehicleNumber', 'driverName', 'driverMobile', 'remarks'] loop
        if p_changes ? k then
            if k = 'vehicleNumber' and char_length(trim(coalesce(p_changes ->> k, ''))) = 0 then raise exception 'the vehicle number cannot be empty'; end if;
            v_changes := v_changes || jsonb_build_object(k, left(nullif(trim(p_changes ->> k), ''), case k when 'remarks' then 500 when 'driverMobile' then 40 else 100 end));
        end if;
    end loop;
    foreach k in array array['grossKg', 'tareKg'] loop
        if p_changes ? k then
            -- Two separate checks: Postgres does not promise to stop at the first half of an "or",
            -- so a text value must be refused before it is ever cast to a number.
            if jsonb_typeof(p_changes -> k) <> 'number' then
                raise exception 'weights must be numbers of 0 or more';
            end if;
            if (p_changes ->> k)::numeric < 0 then
                raise exception 'weights must be numbers of 0 or more';
            end if;
            v_changes := v_changes || jsonb_build_object(k, (p_changes ->> k)::numeric);
        end if;
    end loop;
    if v_changes = '{}'::jsonb then
        raise exception 'nothing to change';
    end if;

    insert into w360.user_commands (client_id, installation_id, kind, payload, created_by)
    values (me.client_id, d.installation_id, 'edit_weighment',
            jsonb_build_object(
                'weighmentId', p_weighment_id, 'expectedRevision', p_expected_revision,
                'slip', d.payload ->> 'slipNumber', 'reason', left(trim(p_reason), 300),
                'requestedBy', coalesce(me.username, me.email), 'changes', v_changes),
            me.user_id)
    returning id into v_id;
    return v_id;
end $$;

create or replace function public.w360_portal_queue_slip_delete(p_weighment_id uuid, p_expected_revision integer, p_reason text)
returns uuid
language plpgsql volatile security definer set search_path = '' as $$
declare
    me w360.portal_users;
    d w360.documents;
    v_id uuid;
begin
    me := w360.portal_writer();
    if char_length(trim(coalesce(p_reason, ''))) < 3 then
        raise exception 'enter the reason for deleting the slip';
    end if;

    select * into d from w360.documents x
     where x.client_id = me.client_id and x.entity_type = 'weighment_transaction' and x.entity_id = p_weighment_id;
    if not found or (cardinality(me.site_ids) > 0 and (d.site_id is null or d.site_id <> all(me.site_ids))) then
        raise exception 'slip not found';
    end if;
    if d.revision <> p_expected_revision then
        raise exception 'this slip was changed after you opened it; reload the list and try again';
    end if;
    if exists (select 1 from w360.user_commands c
                where c.client_id = me.client_id and c.kind in ('edit_weighment', 'delete_weighment')
                  and c.status = 'pending' and c.payload ->> 'weighmentId' = p_weighment_id::text) then
        raise exception 'a change for this slip is already waiting for the PC';
    end if;

    insert into w360.user_commands (client_id, installation_id, kind, payload, created_by)
    values (me.client_id, d.installation_id, 'delete_weighment',
            jsonb_build_object(
                'weighmentId', p_weighment_id, 'expectedRevision', p_expected_revision,
                'slip', d.payload ->> 'slipNumber', 'reason', left(trim(p_reason), 300),
                'requestedBy', coalesce(me.username, me.email)),
            me.user_id)
    returning id into v_id;
    return v_id;
end $$;

-- Waste types, parties, sources and destinations of the PC that holds a slip (for the edit form).
create or replace function public.w360_portal_lookups(p_installation_id uuid)
returns table (entity_type text, entity_id uuid, payload jsonb)
language plpgsql stable security definer set search_path = '' as $$
declare
    me w360.portal_users;
begin
    me := w360.portal_writer();
    if not exists (select 1 from w360.documents i
                    where i.client_id = me.client_id and i.entity_type = 'installation' and i.entity_id = p_installation_id
                      and (cardinality(me.site_ids) = 0 or i.site_id = any(me.site_ids))) then
        raise exception 'PC not found';
    end if;
    return query
    select d.entity_type, d.entity_id, d.payload
      from w360.documents d
     where d.client_id = me.client_id and d.installation_id = p_installation_id
       and d.entity_type in ('material', 'party', 'source', 'destination')
     order by d.entity_type, d.payload ->> 'name'
     limit 5000;
end $$;

-- ---------------------------------------------------------------- Portal: add vehicles and other masters
-- Sends the records to every PC of the chosen locations (none chosen = all the caller may use).
create or replace function public.w360_portal_queue_masters(p_site_ids uuid[], p_items jsonb)
returns integer
language plpgsql volatile security definer set search_path = '' as $$
declare
    me w360.portal_users;
    v_sites uuid[];
    v_pcs uuid[];
    v_rows integer;
begin
    me := w360.portal_writer();

    if jsonb_typeof(p_items) is distinct from 'array' or jsonb_array_length(p_items) not between 1 and 500 then
        raise exception 'send between 1 and 500 records at a time' using errcode = '22023';
    end if;
    if exists (
        select 1 from jsonb_array_elements(p_items) e
         where jsonb_typeof(e) is distinct from 'object'
            or coalesce(e ->> 'entity', '') not in ('vehicle', 'material', 'vehicle_type', 'source', 'destination')
            or coalesce(nullif(trim(case when e ->> 'entity' = 'vehicle' then e ->> 'number' else e ->> 'name' end), ''), '') = '') then
        raise exception 'every record needs a type and a vehicle number or a name' using errcode = '22023';
    end if;

    v_sites := w360.portal_scope(me, p_site_ids);
    select array_agg(x.i) into v_pcs from (
        select d.entity_id as i from w360.documents d
         where d.client_id = me.client_id and d.entity_type = 'installation'
           and (cardinality(v_sites) = 0 or d.site_id = any(v_sites))
        union
        select h.installation_id from w360.installation_heartbeats h
         where h.client_id = me.client_id and (cardinality(v_sites) = 0 or h.site_id = any(v_sites))) x;
    if v_pcs is null then
        raise exception 'no PC is registered for the chosen location yet';
    end if;
    if cardinality(v_pcs) > 50 then
        raise exception 'choose a location: more than 50 PCs would receive this' using errcode = '22023';
    end if;

    insert into w360.user_commands (client_id, installation_id, kind, payload, created_by)
    select me.client_id, i, 'create_master',
           jsonb_strip_nulls(jsonb_build_object(
               'entity', e ->> 'entity',
               'number', left(e ->> 'number', 40), 'type', left(e ->> 'type', 100),
               'driver', left(e ->> 'driver', 100), 'mobile', left(e ->> 'mobile', 40), 'owner', left(e ->> 'owner', 100),
               'tareKg', left(e ->> 'tareKg', 20), 'defaultTareKg', left(e ->> 'defaultTareKg', 20),
               'code', left(e ->> 'code', 40), 'name', left(e ->> 'name', 100), 'category', left(e ->> 'category', 100),
               'location', left(e ->> 'location', 200), 'isDefault', left(e ->> 'isDefault', 10))),
           me.user_id
      from unnest(v_pcs) i cross join jsonb_array_elements(p_items) e;
    get diagnostics v_rows = row_count;
    return v_rows;
end $$;

-- ---------------------------------------------------------------- Portal: what happened to my requests
create or replace function public.w360_portal_requests()
returns table (id uuid, kind text, status text, detail text, payload jsonb, created_at timestamptz, done_at timestamptz)
language plpgsql stable security definer set search_path = '' as $$
declare
    me w360.portal_users;
begin
    me := w360.portal_writer();
    return query
    select c.id, c.kind, c.status, c.detail, c.payload, c.created_at, c.done_at
      from w360.user_commands c
     where c.client_id = me.client_id and c.kind in ('edit_weighment', 'delete_weighment')
       and (me.role = 'client_admin' or c.created_by = me.user_id)
     order by c.created_at desc limit 100;
end $$;

create or replace function public.w360_portal_cancel_request(p_id uuid)
returns void
language plpgsql volatile security definer set search_path = '' as $$
declare
    me w360.portal_users;
begin
    me := w360.portal_writer();
    update w360.user_commands c
       set status = 'cancelled', done_at = now(), detail = 'Cancelled by ' || coalesce(me.username, me.email)
     where c.id = p_id and c.client_id = me.client_id and c.status = 'pending'
       and c.kind in ('edit_weighment', 'delete_weighment')
       and (me.role = 'client_admin' or c.created_by = me.user_id);
    if not found then raise exception 'the request is no longer waiting'; end if;
end $$;

create or replace function public.w360_portal_master_status()
returns jsonb
language plpgsql stable security definer set search_path = '' as $$
declare
    me w360.portal_users;
    r jsonb;
begin
    me := w360.portal_writer();
    select jsonb_build_object(
               'pending', count(*) filter (where c.status = 'pending'),
               'done', count(*) filter (where c.status = 'done'),
               'failed', count(*) filter (where c.status = 'failed'),
               'failures', coalesce((
                   select jsonb_agg(jsonb_build_object('label', coalesce(f.payload ->> 'number', f.payload ->> 'name'), 'entity', f.payload ->> 'entity', 'detail', f.detail) order by f.done_at desc)
                     from (select x.payload, x.detail, x.done_at from w360.user_commands x
                            where x.client_id = me.client_id and x.kind = 'create_master' and x.status = 'failed'
                              and (me.role = 'client_admin' or x.created_by = me.user_id)
                            order by x.done_at desc nulls last limit 20) f), '[]'::jsonb))
      into r
      from w360.user_commands c
     where c.client_id = me.client_id and c.kind = 'create_master'
       and (me.role = 'client_admin' or c.created_by = me.user_id);
    return r;
end $$;

create or replace function public.w360_portal_cancel_masters()
returns integer
language plpgsql volatile security definer set search_path = '' as $$
declare
    me w360.portal_users;
    v_rows integer;
begin
    me := w360.portal_writer();
    update w360.user_commands c
       set status = 'cancelled', done_at = now(), detail = 'Cancelled by ' || coalesce(me.username, me.email)
     where c.client_id = me.client_id and c.kind = 'create_master' and c.status = 'pending'
       and (me.role = 'client_admin' or c.created_by = me.user_id);
    get diagnostics v_rows = row_count;
    return v_rows;
end $$;

-- ---------------------------------------------------------------- PC side
-- The Super Admin's request list stays about users (slip and vehicle requests have their own lists).
create or replace function public.w360_admin_commands(p_client_id uuid default null)
returns table (id uuid, client_id uuid, installation_id uuid, kind text, status text, detail text, payload jsonb, created_at timestamptz, done_at timestamptz)
language plpgsql stable security definer set search_path = '' as $$
begin
    perform w360.require_superadmin();
    return query
    select c.id, c.client_id, c.installation_id, c.kind, c.status, c.detail, c.payload - 'password', c.created_at, c.done_at
      from w360.user_commands c
     where c.kind in ('create_user', 'reset_password', 'set_active') and (p_client_id is null or c.client_id = p_client_id)
     order by c.created_at desc limit 200;
end $$;

-- Batch acknowledgement. When a PC confirms that it deleted a slip, the cloud copies go too.
create or replace function public.w360_ack_commands(p_results jsonb)
returns integer
language plpgsql volatile security definer set search_path = '' as $$
declare
    me record;
    rec record;
    v_rows integer := 0;
begin
    select * into me from w360.caller();
    if jsonb_typeof(p_results) is distinct from 'array' or jsonb_array_length(p_results) > 500 then
        raise exception 'p_results must be an array of at most 500 items' using errcode = '22023';
    end if;
    for rec in
        update w360.user_commands c
           set status = case when (r ->> 'ok')::boolean then 'done' else 'failed' end,
               detail = left(coalesce(r ->> 'detail', ''), 300),
               payload = c.payload - 'password',
               done_at = now()
          from jsonb_array_elements(p_results) r
         where c.id = (r ->> 'id')::uuid and c.installation_id = me.installation_id and c.client_id = me.client_id and c.status = 'pending'
        returning c.kind, c.status, c.client_id, c.payload
    loop
        v_rows := v_rows + 1;
        if rec.kind = 'delete_weighment' and rec.status = 'done' then
            perform w360.purge_weighment(rec.client_id, (rec.payload ->> 'weighmentId')::uuid);
        end if;
    end loop;
    return v_rows;
end $$;

-- ---------------------------------------------------------------- Grants
do $$
declare f text;
begin
    for f in select unnest(array[
        'w360_admin_portal_users(uuid)', 'w360_admin_create_portal_user(uuid,text,text,text,text,uuid[])',
        'w360_admin_update_portal_user(uuid,text,text,uuid[])', 'w360_admin_commands(uuid)',
        'w360_portal_me()', 'w360_portal_entries(text,text,uuid,timestamptz,timestamptz,integer,integer)',
        'w360_portal_users()', 'w360_portal_create_user(text,text,text,text,uuid[])', 'w360_portal_update_user(uuid,text,text,uuid[])',
        'w360_portal_queue_slip_edit(uuid,integer,jsonb,text)', 'w360_portal_queue_slip_delete(uuid,integer,text)',
        'w360_portal_lookups(uuid)', 'w360_portal_queue_masters(uuid[],jsonb)', 'w360_portal_requests()',
        'w360_portal_cancel_request(uuid)', 'w360_portal_master_status()', 'w360_portal_cancel_masters()',
        'w360_ack_commands(jsonb)'])
    loop
        execute format('revoke all on function public.%s from public, anon', f);
        execute format('grant execute on function public.%s to authenticated', f);
    end loop;
end $$;

-- ===== migrations/20261224000001_w360_slip_import.sql =====
-- =============================================================================
-- Super Admin: send a weighbridge sheet to one PC, which replaces its slips of the chosen days.
--
--   * The PC stays the owner of the slips. It checks the sheet with its own rules, saves a copy of its
--     database, replaces the slips, and then asks the cloud to remove the old cloud copies.
--   * Needs app version 0.4.39 or later on that PC.
--
-- Run after 20261219000001_w360_portal_write.sql. Safe to run again.
-- =============================================================================

alter table w360.user_commands drop constraint if exists user_commands_kind_check;
alter table w360.user_commands add constraint user_commands_kind_check
    check (kind in ('create_user', 'reset_password', 'set_active', 'create_master', 'edit_weighment', 'delete_weighment', 'import_slips'));

create or replace function public.w360_admin_queue_slip_import(p_client_id uuid, p_installation_id uuid, p_payload jsonb)
returns uuid
language plpgsql volatile security definer set search_path = '' as $$
declare
    v_id uuid;
    v_from date;
    v_to date;
    v_version text;
    v_parts text[];
begin
    perform w360.require_superadmin();

    v_from := (p_payload ->> 'from')::date;
    v_to := (p_payload ->> 'to')::date;
    if v_from is null or v_to is null or v_to < v_from or v_to - v_from > 31 then
        raise exception 'choose a first and last day, at most 31 days apart' using errcode = '22023';
    end if;
    if jsonb_typeof(p_payload -> 'rows') is distinct from 'array'
       or jsonb_array_length(p_payload -> 'rows') not between 2 and 10000 then
        raise exception 'the sheet must have between 1 and 10000 rows' using errcode = '22023';
    end if;

    select h.app_version into v_version from w360.installation_heartbeats h
     where h.client_id = p_client_id and h.installation_id = p_installation_id;
    if not found then
        raise exception 'that PC is not registered to this company' using errcode = '22023';
    end if;
    v_parts := regexp_match(coalesce(v_version, ''), '^(\d+)\.(\d+)\.(\d+)');
    if v_parts is null or v_parts::integer[] < array[0, 4, 39] then
        raise exception 'update that PC to version 0.4.39 or later first (it reports %)', coalesce(v_version, 'no version') using errcode = '22023';
    end if;
    if exists (select 1 from w360.user_commands c
                where c.installation_id = p_installation_id and c.kind = 'import_slips' and c.status = 'pending') then
        raise exception 'a sheet is already waiting for that PC' using errcode = '22023';
    end if;

    insert into w360.user_commands (client_id, installation_id, kind, payload, created_by)
    values (p_client_id, p_installation_id, 'import_slips',
            jsonb_build_object(
                'from', v_from, 'to', v_to,
                'firstNumber', p_payload -> 'firstNumber',
                'renumberLater', coalesce((p_payload ->> 'renumberLater')::boolean, false),
                'rows', p_payload -> 'rows'),
            auth.uid())
    returning id into v_id;
    return v_id;
end $$;

create or replace function public.w360_admin_slip_imports(p_client_id uuid)
returns table (id uuid, installation_id uuid, status text, detail text, from_day date, to_day date, created_at timestamptz, done_at timestamptz)
language plpgsql stable security definer set search_path = '' as $$
begin
    perform w360.require_superadmin();
    return query
    select c.id, c.installation_id, c.status, c.detail, (c.payload ->> 'from')::date, (c.payload ->> 'to')::date, c.created_at, c.done_at
      from w360.user_commands c
     where c.client_id = p_client_id and c.kind = 'import_slips'
     order by c.created_at desc limit 50;
end $$;

-- PC side: remove the cloud copies of the slips this request replaced. Only the PC's own slips of the
-- requested days can be removed, and only while the request is waiting for that PC.
create or replace function public.w360_purge_replaced_slips(p_command_id uuid, p_ids uuid[])
returns integer
language plpgsql volatile security definer set search_path = '' as $$
declare
    me record;
    c w360.user_commands;
    v_id uuid;
    v_count integer := 0;
begin
    select * into me from w360.caller();
    select * into c from w360.user_commands x
     where x.id = p_command_id and x.kind = 'import_slips' and x.status = 'pending'
       and x.client_id = me.client_id and x.installation_id = me.installation_id;
    if not found then
        raise exception 'no such request' using errcode = '42501';
    end if;

    for v_id in
        select d.entity_id from w360.documents d
         where d.client_id = me.client_id and d.installation_id = me.installation_id
           and d.entity_type = 'weighment_transaction' and d.entity_id = any(p_ids)
           and (d.payload ->> 'createdAtUtc')::timestamptz >= (c.payload ->> 'from')::date - interval '1 day'
           and (d.payload ->> 'createdAtUtc')::timestamptz < (c.payload ->> 'to')::date + interval '2 days'
    loop
        perform w360.purge_weighment(me.client_id, v_id);
        v_count := v_count + 1;
    end loop;
    return v_count;
end $$;

-- As before, and also drops the sheet once a request is finished.
create or replace function public.w360_ack_commands(p_results jsonb)
returns integer
language plpgsql volatile security definer set search_path = '' as $$
declare
    me record;
    v_rows integer;
begin
    select * into me from w360.caller();
    if jsonb_typeof(p_results) is distinct from 'array' or jsonb_array_length(p_results) > 500 then
        raise exception 'p_results must be an array of at most 500 items' using errcode = '22023';
    end if;
    update w360.user_commands c
       set status = case when (r ->> 'ok')::boolean then 'done' else 'failed' end,
           detail = left(coalesce(r ->> 'detail', ''), 300),
           payload = c.payload - 'password' - 'rows',
           done_at = now()
      from jsonb_array_elements(p_results) r
     where c.id = (r ->> 'id')::uuid and c.installation_id = me.installation_id and c.client_id = me.client_id and c.status = 'pending';
    get diagnostics v_rows = row_count;
    return v_rows;
end $$;

do $$
declare f text;
begin
    foreach f in array array[
        'w360_admin_queue_slip_import(uuid,uuid,jsonb)', 'w360_admin_slip_imports(uuid)',
        'w360_purge_replaced_slips(uuid,uuid[])', 'w360_ack_commands(jsonb)']
    loop
        execute format('revoke all on function public.%s from public, anon', f);
        execute format('grant execute on function public.%s to authenticated', f);
    end loop;
end $$;

-- Fix: 20261224000001 redefined w360_ack_commands without the step that removes a slip from the cloud once the PC
-- has carried out a portal delete request. This puts that step back and keeps the stripping of imported rows.
create or replace function public.w360_ack_commands(p_results jsonb)
returns integer
language plpgsql volatile security definer set search_path = '' as $$
declare
    me record;
    rec record;
    v_rows integer := 0;
begin
    select * into me from w360.caller();
    if jsonb_typeof(p_results) is distinct from 'array' or jsonb_array_length(p_results) > 500 then
        raise exception 'p_results must be an array of at most 500 items' using errcode = '22023';
    end if;
    for rec in
        update w360.user_commands c
           set status = case when (r ->> 'ok')::boolean then 'done' else 'failed' end,
               detail = left(coalesce(r ->> 'detail', ''), 300),
               payload = c.payload - 'password' - 'rows',
               done_at = now()
          from jsonb_array_elements(p_results) r
         where c.id = (r ->> 'id')::uuid and c.installation_id = me.installation_id and c.client_id = me.client_id and c.status = 'pending'
        returning c.kind, c.status, c.client_id, c.payload
    loop
        v_rows := v_rows + 1;
        if rec.kind = 'delete_weighment' and rec.status = 'done' then
            perform w360.purge_weighment(rec.client_id, (rec.payload ->> 'weighmentId')::uuid);
        end if;
    end loop;
    return v_rows;
end $$;


-- ===== migrations/20261226000001_w360_portal_vehicle_lookups.sql =====
-- =============================================================================
-- Client portal: the slip download shows the Vehicle Type, so the lookups also return
-- vehicles and vehicle types.
--
-- Run after 20261219000001_w360_portal_write.sql. Safe to run again.
-- =============================================================================

-- Waste types, parties, sources, destinations, vehicles and vehicle types of the PC that holds a slip
-- (for the edit form and the slip download).
create or replace function public.w360_portal_lookups(p_installation_id uuid)
returns table (entity_type text, entity_id uuid, payload jsonb)
language plpgsql stable security definer set search_path = '' as $$
declare
    me w360.portal_users;
begin
    me := w360.portal_writer();
    if not exists (select 1 from w360.documents i
                    where i.client_id = me.client_id and i.entity_type = 'installation' and i.entity_id = p_installation_id
                      and (cardinality(me.site_ids) = 0 or i.site_id = any(me.site_ids))) then
        raise exception 'PC not found';
    end if;
    return query
    select d.entity_type, d.entity_id, d.payload
      from w360.documents d
     where d.client_id = me.client_id and d.installation_id = p_installation_id
       and d.entity_type in ('material', 'party', 'source', 'destination', 'vehicle', 'vehicle_type')
     order by d.entity_type, d.payload ->> 'name', d.entity_id
     limit 20000;
end $$;
