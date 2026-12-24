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
