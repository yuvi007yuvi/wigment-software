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
         seq = nextval(pg_get_serial_sequence('w360.documents', 'seq'))
   where client_id = p_client_id
     and entity_type = 'client'
     and entity_id = p_client_id;

  return v_license;
end;
$$;
