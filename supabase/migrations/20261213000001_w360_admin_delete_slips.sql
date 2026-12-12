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
