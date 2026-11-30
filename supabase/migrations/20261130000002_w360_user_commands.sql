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
