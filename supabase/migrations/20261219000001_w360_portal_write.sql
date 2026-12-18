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
