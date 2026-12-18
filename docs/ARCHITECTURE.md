# MRF Weighment: Architecture

This file is updated as each phase lands. The source of requirements is the PRD.

## Layers and dependency rule

```
Desktop (WPF, MVVM) ──► Application ──► Domain
Infrastructure / LocalDatabase / CloudSync / Hardware / Printing / Reporting
        └──── implement Application ports (interfaces) ────┘
```

- **Domain** (`MRF.Weighment.Domain`) holds entities, value objects and business rules. It has no package dependencies and does no I/O.
- **Application** (`MRF.Weighment.Application`) holds use cases and *ports*, the interfaces in `Abstractions/Ports.cs` that infrastructure implements. It has no UI, database or hardware code.
- **Desktop** (`MRF.Weighment.Desktop`) is the WPF shell. It composes everything through `Microsoft.Extensions.Hosting` DI.

Projects from the PRD's structure are added in the phase that first needs them. That way no empty projects sit in the solution:

| Project | Phase |
|---|---|
| ClientConfiguration (done; Application → ClientConfiguration → Domain) | 2 |
| LocalDatabase (EF Core + SQLite, migrations), Security (done; both implement Application ports) | 3 |
| Hardware (serial/TCP + simulator; done, references only ClientConfiguration) | 5 |
| Printing (QuestPDF; done) | 6 |
| CloudSync (Supabase) | 7 |
| Reporting (ClosedXML/CSV/PDF) | 8 |
| Infrastructure (backup, integrity) | 9 |

## Key decisions (Phase 1)

| Topic | Decision | Why |
|---|---|---|
| Identifiers | Every entity id is a UUID v7, generated on the client (`Entity.NewId`) | Records can be created offline. v7 is time-ordered, so it indexes well in SQLite and Postgres. |
| Tenancy | Every tenant record implements `ITenantEntity` (ClientId); site records implement `ISiteEntity` | Supports RLS in the cloud and scoped queries locally. Repositories take clientId and siteId explicitly. |
| Cross-tenant access | A record from another client or site returns **NotFound**, not AccessDenied | Doesn't reveal that the record exists. |
| Weights | `Weight` is an exact `decimal` in kg with at most gram resolution. Floating point is never used. | Precision-safe storage and arithmetic. Display unit and decimals are configuration. |
| Gross/Tare | Decided by the transaction's `WeighmentSequence` (GrossFirst/TareFirst). The completion step fails if gross < tare. | Matches both PRD sequences. A wrong-order entry is caught rather than silently swapped. |
| Concurrency | `Revision` increments on every change, and commands carry `ExpectedRevision` | Gives local optimistic concurrency, and the same number is used for sync conflict detection. |
| Sync | **Transactional outbox**: each change writes the entity, its audit entry and a `SyncOutboxItem` in one local commit | A weighment can never be saved without being queued for upload, and it never waits on the cloud. |
| Audit | `AuditEntry` holds JSON snapshots of the previous and new values plus a reason | The audit trail stays self-contained after later edits. |
| Permissions | `Permission` enum plus `DefaultRolePermissions` matrix. The session exposes *effective* permissions. | Clients can override role permissions in configuration (Phase 2/3). The same permission names are used in the cloud RLS policies (Phase 7). |
| Errors | `DomainException.Code` is a stable code such as `weighment.gross_less_than_tare` | The UI and cloud API map codes to messages, and tests assert on codes rather than on message text. |

## Slip number uniqueness across offline installations

Slip numbers come from `SlipNumberFormat`, for example `{PREFIX}/{YYYY}/{INST}/{SEQ:5}` → `MRF/2026/A1/00001`.

- Each installation keeps its own counter per *period key*. The period key comes from the reset policy: Never, Yearly, Monthly or Daily.
- A reset policy is only accepted if the pattern contains the matching date tokens. Otherwise numbers would repeat after a reset.
- **If a site has more than one installation, the pattern must include `{INST}`**, an installation code issued at registration. Two offline installations then can never produce the same number. `SlipNumberFormat.IsUniqueAcrossInstallations` lets configuration validation enforce this in Phase 2.
- The PRD example `MRF/2026/00001` (no `{INST}`) is only safe for a site with a single installation.
- Alternative, if a client insists on a shared sequence without an installation code: cloud-allocated number blocks. This is not implemented, because it needs connectivity before the next block can be issued.

## Client configuration (Phase 2)

- Each client has one `ClientConfigurationProfile`. It holds client-wide **defaults** plus optional **per-site overrides**.
- An override replaces a whole section (General, Weighment or Slip) for that site. There is no field-by-field merging, so what applies at a site is always one complete, visible section.
- The profile has a single `Revision`. It is used for optimistic concurrency and for sync, and is audited as entity type `client_configuration`.
- Validation runs against the facts of each **site**, such as its number of active installations. A change is rejected, with every issue listed by site code, if it would make *any* active site invalid. Creating or reactivating a site also re-validates.
- Storage and distribution format: strict JSON (`ConfigurationJson`). It carries a `schemaVersion`, writes enums as names and weights as exact kg decimals, and rejects unknown fields. A newer schema is refused rather than partially applied.
- Client isolation: every query takes the session's ClientId. Another client's site or client record returns NotFound.

## Local database (Phase 3)

| Convention | Rule |
|---|---|
| Location | `<data directory>\weighment.db`. WAL journal mode, foreign keys on. |
| Timestamps | Stored as UTC ticks (`INTEGER`), so they sort and compare correctly in SQLite. |
| Weights | Stored as whole grams (`INTEGER`) and converted to and from the exact `Weight` type. |
| Enums | Stored by **name**, so reordering an enum can never reinterpret old rows. |
| Naming | snake_case tables and columns, matching the future Postgres schema. Owned value-object columns are prefixed with their navigation name, e.g. `address_line1`, `license_status`. |
| Concurrency | `revision` is an optimistic concurrency token on clients, sites, installations, users, weighments and configuration profiles. |
| Immutability | Triggers make `audit_entries` append-only and stop `weighment_transactions` and `slip_prints` from being deleted. `WeighmentDbContext` enforces the same rules in code. The one exception is a deletion ordered from the web portal (see Security rules): the delete triggers stand down only for a weighment listed in `purge_authorisations`, which exists only inside that one transaction. |
| Configuration | One row per client in `configuration_profiles`, holding the canonical JSON document. |
| Identity | `local_installation` has one row (`id = 1`, enforced by a CHECK constraint). It records which client, site and installation this database belongs to. |

**Migrations.** Use the local `dotnet-ef` tool (pinned in `dotnet-tools.json`):

```powershell
dotnet tool restore
dotnet ef migrations add <Name> --project src/MRF.Weighment.LocalDatabase --startup-project src/MRF.Weighment.LocalDatabase --output-dir Migrations
```

The app applies pending migrations at startup. A test fails if the model has changes no migration captures.

**Migration rules learned the hard way (Phase 4):**
- **Backup first.** Some SQLite schema changes (table rebuilds) cannot run in one transaction. So before upgrading an existing database, `InitializeAsync` takes a `VACUUM INTO` copy to `backups\pre-migration-<last-applied>-<utc>.db`.
- **Rebuilds drop triggers.** A SQLite table rebuild (adding a foreign key, changing a column) drops that table's triggers. EF runs rebuilds at the **end** of a migration, so trigger SQL inside the same migration runs too early and is lost. Restore triggers in a **separate, later** migration (see `RestoreWeighmentTriggers`). The test `Protective_triggers_exist_after_all_migrations` fails if any trigger is missing.
- **Test upgrades against a real file.** Upgrade tests must use a file database: `VACUUM INTO` from an in-memory database writes to memory, not disk.

**Unit of work.** Each UI action runs in its own DI scope, which gives it one `DbContext`. A failed save clears that context, so a retry can't half-apply earlier changes.

## Sign-in and users (Phase 3)

- Passwords are hashed with PBKDF2-HMAC-SHA256: 600,000 iterations, a 16-byte random salt and a 32-byte hash, in the format `pbkdf2-sha256$iter$salt$hash`. A weaker stored hash is upgraded at the user's next successful sign-in.
- Unknown usernames and wrong passwords produce the same message, and both run a password-hash check so the response time doesn't differ. Every attempt is audited. Failures by unknown users use the well-known `Unauthenticated` user id.
- Lockout counters are per-installation security state. They don't bump the user's `revision` and are not synced.
- **Effective permissions** = the role's override in the client's `SecuritySettings`, or else the default matrix. Super Admin users never exist locally.

## Weighbridge indicator (Phase 5)

```
transport (Serial | TCP | Simulator) → FrameSplitter → RegexFrameParser → StabilityDetector → IndicatorMonitor.Current
                                                                                        ↓
                                              UI live panel (display only)   TryGetCapturableWeight → WeighmentService (Automatic)
```

- **Configuration, not code, per brand.** Every indicator differs in framing, field layout, units and status flags. The parser is a regular expression with named groups, set per site in `HardwareSettings.Parser`. Onboarding a new indicator means capturing a few real frames, writing and validating the pattern, and recording it in the client's configuration.
- **Stability.** Choose software stability (spread within a threshold over a window), the indicator's own stable flag, or both.
- **Captures are taken from the monitor, never from the screen.** The reading must be live, stable, non-negative and fresh (within `MaxReadingAgeMilliseconds`).
- **Resilience.** Reconnects with exponential backoff (1 s up to 30 s). A watchdog shows NoData when frames stop arriving, and forces a reconnect after a silence three times the no-data timeout.
- **Simulator.** It sends the default frame format through the same splitter and parser path as real hardware, so the whole pipeline is exercised in development and training.

## Slips (Phase 6)

- **Data in Application, rendering in Printing.** `SlipService.PrepareAsync` produces a fully formatted `SlipData`. `SlipRenderer` only lays it out. One QuestPDF document produces the PDF and the preview/print images, so they cannot differ.
- **Original vs duplicate.** This is decided by the count in the append-only `slip_prints` table. Print 1 is the original, and every later print or export is a duplicate.
- **Stale previews.** `RecordPrintAsync` takes the print number shown in the preview and refuses if another print happened in between.
- **Record before output.** Output is recorded *before* it is sent to the printer or disk. A failed print therefore makes the next print a duplicate; it never leaves two "originals".
- **Thermal vs A4 marking.** Thermal printers get a text banner instead of a grey watermark. On A4, the watermark is drawn *behind* the content so it can never hide a weight.

## Data directory

`%ProgramData%\MRF.Weighment\` holds the SQLite database `weighment.db`, `logs\` (Serilog, daily rolling, 30 days kept) and backups (Phase 9). Set the environment variable `MRF_WEIGHMENT_DATA_DIR` to use a different folder, for example for testing, so test data never mixes with a real installation.

## Security rules (all phases)

- The Supabase service-role key is never shipped in the desktop app. The desktop uses an installation-scoped identity with RLS-restricted access (Phase 7).
- Operators in the desktop app never delete verified transactions. Cancellation is a status change with a mandatory reason and an audit entry.
- **One deliberate exception:** a portal user with the Full access (or Client Admin) role can have a slip removed completely, and can correct its details and weights, from the web. The request goes to the PC that holds the slip (`edit_weighment` / `delete_weighment` in the request queue); the PC refuses it if the slip changed since the page was opened, applies it with its own rules, and writes an audit entry (`WeighmentAmended` / `WeighmentDeleted`) with the portal username and the reason. A delete audit entry keeps the whole slip as it was, and the audit trail itself stays append-only.

## Cloud sync (Phase 7)

- **The cloud is a document store, not a copy of the local schema.** `w360.documents` holds one JSON snapshot per (client, entity type, id) with its revision. The local schema can then evolve without cloud migrations for every column.
- **Trust comes from the token.** RPCs read `client_id`, `site_id` and `installation_id` from the installation's JWT `app_metadata`, which only the Super Admin can set. The desktop never holds the service-role key.
- **Revision decides.** A higher revision is applied (the old one goes to history). The same revision and hash is a duplicate. Anything else is a conflict, kept for review and never overwritten.
- **Delivery state is separate.** Delivery state for the outbox is kept in `sync_deliveries`, so the outbox table, which every business transaction writes, keeps its original shape.
