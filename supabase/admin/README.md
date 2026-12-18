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

## Super Admin web console (online)

A single web page, `web/admin/index.html`, lets a Super Admin see everything online: registered companies, their PCs (online or not, queue size, app version), and their vehicles, waste types, locations, users, weighments, slip prints and audit trail. It can also issue registration codes and publish roles and settings to every PC of a company.

**One-time setup**

1. In the SQL Editor, run `supabase/migrations/20261130000001_w360_superadmin.sql` (after the two earlier files). It only adds functions that refuse anyone who is not a Super Admin.
2. In **Authentication → Users → Add user**, create your own login (a real email and a strong password, *Auto Confirm User* on).
3. Make it a Super Admin. Only a project admin can do this, never the user themselves:

   ```sql
   update auth.users
      set raw_app_meta_data = coalesce(raw_app_meta_data, '{}'::jsonb) || '{"role": "superadmin"}'::jsonb
    where email = 'you@yourcompany.in';
   ```

4. Open `web/admin/index.html`: double-click it, or host the `web/admin` folder on any static host (Netlify, GitHub Pages, Cloudflare Pages). Use HTTPS if you host it, and keep the link to yourself. Enter the project URL and the **anon / publishable** key (never `service_role`), then sign in with your Super Admin login.

**What each tab does**

| Tab | Use |
|---|---|
| Companies | All registered companies with sites, PCs, users, weighment totals and last activity. Click one to select it. |
| PCs | Every installation, with last contact, uploads waiting, and app version. Block a PC by banning its login under Authentication → Users. |
| Data | Browse and search a selected company's weighments, slips, vehicles, waste types, locations, destinations, users and audit. Click a row for the full record. Download the page as CSV. |
| Users | Add a user on a chosen PC, reset a password, or activate/deactivate a user. See below. |
| Masters | Send vehicles, waste types, vehicle types, locations and destinations to a project's PCs, one by one or from an Excel/CSV sheet. See below. |
| Roles & settings | See the company's roles. Add a custom role, or edit the configuration JSON, then **Publish to all PCs**. The PCs pull it at their next sync and users get new permissions at their next sign-in. |
| Registration codes | One-time codes for a new PC of a company, or for a new company. |
| Sync conflicts | Records two PCs changed at once. Nothing is overwritten. |

**Limits to know**
- Data appears online only after a PC has synced it. A PC that is offline shows its last upload.
- Users are uploaded for viewing without passwords. Create or reset users on the PC (Users page); the web console cannot set passwords.
- A configuration published here is refused by a PC that has unsynced local setting changes; the PC records a conflict instead of losing its edit.

### Users from the web console

Run `supabase/migrations/20261130000002_w360_user_commands.sql` once (after `20261130000001_w360_superadmin.sql`). The **Users** tab then lets you:

- **Add a user** on a PC: pick the PC, username, name, role (built-in or a custom role) and a temporary password (use **Generate**).
- **Reset a password**, or **deactivate / activate** a user, from the user list.

Each action is a *request* that goes to that PC. The PC fetches it at its next sync, applies it, and reports back; the **Requests** table shows *waiting for PC*, *done* or *failed* with the reason (for example, a username that already exists). A waiting request can be cancelled.

How passwords are handled:
- The temporary password is shown to you once on the page. It sits in the request until the PC confirms it (or you cancel), then the cloud removes it. The list never shows passwords.
- The PC hashes the password itself, and the user must change it at their first sign-in.
- Every change is recorded in the PC's audit trail as made by the cloud sync service, with the request id.

Limits: it needs the PC to be online and running a version with this feature (v0.4.0 or later). A custom role can only be given to a user after the PC has received the configuration containing it (publish it from **Roles & settings** first). The PC refuses to deactivate its last active Client Admin.

### Project master data from the web console

Run `supabase/migrations/20261201000001_w360_master_commands.sql` once (or run `supabase/setup-all.sql`, which contains everything). The **Masters** tab then lets you:

1. Pick the company (the project) at the top.
2. Choose who receives the records: **all PCs of the company**, or one PC.
3. Add one record, or upload an **Excel (.xlsx) or CSV** sheet. Use **Download blank template** for the headings of each record type; headings can be in any order. Records are checked in the browser first, and the page shows how many requests it will queue (records × PCs).
4. Watch **Progress**: per PC, how many records are waiting, done, failed or cancelled, and the reason for each failure.

The PC applies each record at its next sync with the same rules as the app's **Project Data** import: existing records (same vehicle number or code) are skipped, missing codes are generated, missing vehicle types are created, and changes are audited. It handles up to a few hundred records per sync run. **Cancel waiting records** stops a wrong upload that has not been applied yet.

Limits: the PC must be online and on a version with this feature (v0.4.0 or later). Records are added only: this does not edit or deactivate existing ones.

### Client web portal: usernames, roles, and changes from the web

Run `supabase/setup-all.sql` again (or, in order, `20261214000001_w360_portal.sql` and `20261219000001_w360_portal_write.sql`). Then give a company's staff a web login:

1. Open **Client portal access** (pick the company at the top). Create a user with a **username** (3-32 letters, digits, dot, underscore, dash), a password, a role and the locations they may use (none ticked = all). Send them the portal link (**Copy link with connection details**), the username and the password. They sign in at `/portal/`.
2. A **Client Admin** can then create and manage the other users of their own company from the portal's **Users** tab.

| Role | Can do |
|---|---|
| Viewer | See weighment entries. |
| Reports | Entries and slip prints. |
| **Full access** | Entries and slip prints; **edit** a slip (details and weights); **delete** a slip; **add** vehicles, waste types, vehicle types, sources and destinations. |
| Client Admin | Everything Full access can, and manages the company's portal users. Created by the Super Admin. |

Every change is limited to the locations the user was given, and is checked on the server on every call (disabling a user or changing their locations takes effect at once).

**How a change reaches the slip.** The PC owns its data, so a web change is a *request* to the PC that holds the slip, like the user and master requests above:

- **Edit**: vehicle number, waste type, supplier/customer, source, destination, driver, mobile, remarks, gross and tare weight, with a reason. The PC refuses the request if the slip changed on the PC after the web page was opened (the user reloads and tries again), applies it with its own rules (gross cannot be less than tare, the master must be available at the site), and uploads the new version. A weight that is changed is stored as a manual entry. The slip number and the times never change.
- **Delete**: the PC removes the slip and its print records for good. The cloud copy is removed only when the PC confirms. The PC keeps an **audit entry holding the whole slip as it was**, who asked, and the reason; that record cannot be removed.
- **Add vehicles and lists**: the same as the Super Admin's Masters tab, to every PC of the chosen location.

The portal's **Requests** tab shows *waiting for the PC*, *done* or *refused by the PC* with the reason. A waiting request can be cancelled. The PC must be online and on a version that has this feature; an older PC refuses the request with a message, nothing is lost.

Every edit and delete appears in the PC's audit trail (Audit tab on the Super Admin Data page) as made by the cloud sync service, with the portal username in the reason.
