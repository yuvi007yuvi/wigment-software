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
