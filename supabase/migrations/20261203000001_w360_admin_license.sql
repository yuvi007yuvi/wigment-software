-- Allow Super Admin to update a company's licence status, max PCs, and expiry date.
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
begin
  perform w360.require_superadmin();

  v_license := jsonb_build_object(
    'status', coalesce(nullif(trim(p_status), ''), 'active'),
    'maxPcs', greatest(coalesce(p_max_pcs, 1), 1),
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

grant execute on function public.w360_admin_set_license(uuid, text, integer, timestamptz) to authenticated;
