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
