-- Fix: 20261224000001 redefined w360_ack_commands without the step that removes a slip from the cloud once the PC
-- has carried out a portal delete request. This puts that step back and keeps the stripping of imported rows.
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
               payload = c.payload - 'password' - 'rows',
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
