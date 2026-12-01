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
