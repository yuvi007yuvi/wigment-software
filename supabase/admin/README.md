# Cloud setup (Super Admin)

These steps run **in the Supabase dashboard**, by a Super Admin. The desktop app never holds the `service_role` key. Installations sign in with their own restricted account.

## 1. Create the sync schema (once per project)

1. Open **SQL Editor**.
2. Paste the contents of `supabase/migrations/20261125000001_w360_sync.sql` and run it.

What the script touches:
- It creates the schema `w360` and four functions named `public.w360_*`.
- It **does not change the existing WSMS tables** in `public`, so the live WSMS keeps working.
- It is safe to run again.

## 2. Register an installation (once per desktop PC)

**On the desktop PC:** open **Settings → Cloud sync** and copy the **Client ID, Site ID and Installation ID** shown there.

**In Supabase:**

1. Go to **Authentication → Users → Add user**.
   - Email: an address for the installation, e.g. `install-a1.site1@yourcompany.in`. It does not need a real mailbox.
   - Password: a strong password.
   - Turn on *Auto Confirm User*.
2. In **SQL Editor**, give the account its identity. Use the values copied from the PC:

   ```sql
   update auth.users
      set raw_app_meta_data = coalesce(raw_app_meta_data, '{}'::jsonb) || jsonb_build_object(
            'role', 'installation',
            'client_id', '<CLIENT-ID>',
            'site_id', '<SITE-ID>',
            'installation_id', '<INSTALLATION-ID>')
    where email = 'install-a1.site1@yourcompany.in';
   ```

   `app_metadata` can only be changed by an admin, never by the installation. That is why the cloud trusts these IDs.

**Back on the PC:** in **Settings → Cloud sync**, enter:
- the project URL (`https://<project>.supabase.co`);
- the **anon / publishable** key (Project Settings → API);
- the installation email and password.

Then press **Save & test**. The credentials are stored encrypted with Windows DPAPI.

## 3. Monitoring

These queries run in the SQL editor:

```sql
-- Last contact and queue size per installation
select * from w360.installation_heartbeats order by last_seen_at desc;

-- Open conflicts to review (nothing is ever silently overwritten)
select * from w360.conflicts where resolved_at is null order by detected_at desc;

-- Synced records per client and type
select client_id, entity_type, count(*) from w360.documents group by 1, 2 order by 1, 2;
```

## Revoking an installation

Delete or ban its user under **Authentication → Users**. That installation's sync stops at the next attempt. Its local data stays on the PC.
