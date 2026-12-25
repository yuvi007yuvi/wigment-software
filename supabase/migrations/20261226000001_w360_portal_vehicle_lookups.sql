-- =============================================================================
-- Client portal: the slip download shows the Vehicle Type, so the lookups also return
-- vehicles and vehicle types.
--
-- Run after 20261219000001_w360_portal_write.sql. Safe to run again.
-- =============================================================================

-- Waste types, parties, sources, destinations, vehicles and vehicle types of the PC that holds a slip
-- (for the edit form and the slip download).
create or replace function public.w360_portal_lookups(p_installation_id uuid)
returns table (entity_type text, entity_id uuid, payload jsonb)
language plpgsql stable security definer set search_path = '' as $$
declare
    me w360.portal_users;
begin
    me := w360.portal_writer();
    if not exists (select 1 from w360.documents i
                    where i.client_id = me.client_id and i.entity_type = 'installation' and i.entity_id = p_installation_id
                      and (cardinality(me.site_ids) = 0 or i.site_id = any(me.site_ids))) then
        raise exception 'PC not found';
    end if;
    return query
    select d.entity_type, d.entity_id, d.payload
      from w360.documents d
     where d.client_id = me.client_id and d.installation_id = p_installation_id
       and d.entity_type in ('material', 'party', 'source', 'destination', 'vehicle', 'vehicle_type')
     order by d.entity_type, d.payload ->> 'name', d.entity_id
     limit 20000;
end $$;
