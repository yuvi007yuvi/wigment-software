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
| LocalDatabase (EF Core + SQLite, migrations), Security | 3 |
| Hardware (serial/TCP + simulator) | 5 |
| Printing (QuestPDF) | 6 |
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

## Data directory

`%ProgramData%\MRF.Weighment\` holds the SQLite database (Phase 3), `logs\` (Serilog, daily rolling, 30 days kept) and backups (Phase 9).

## Security rules (all phases)

- The Supabase service-role key is never shipped in the desktop app. The desktop uses an installation-scoped identity with RLS-restricted access (Phase 7).
- The desktop app never deletes verified transactions. Cancellation is a status change with a mandatory reason and an audit entry.
