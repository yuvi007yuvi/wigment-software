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
