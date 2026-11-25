# Development Phases

A phase is marked done only when it builds with zero warnings and all of its tests pass on a real build. Hardware, sync and installer items are only marked tested once they have been run against the real target.

| # | Phase | Status |
|---|---|---|
| 1 | Core application and architecture | **Done** (2026-11-25) |
| 2 | Client and site management | **Done** (2026-11-25) |
| 3 | Local database (EF Core + SQLite) and user management | Next |
| 4 | Weighment operations (UI + persistence) | Pending |
| 5 | Hardware integration | Pending. **Needs indicator brand/model/protocol specs** |
| 6 | Slip generation and printing | Pending |
| 7 | Cloud integration and synchronization (Supabase) | Pending. Needs a Supabase project |
| 8 | Reports and analytics | Pending |
| 9 | Security, audit and backup | Pending |
| 10 | Testing, installer (WiX) and deployment | Pending |

## Phase 1: verification record (2026-11-25)

- Toolchain: .NET SDK 10.0.404 on Windows 11 x64.
- `dotnet build MRF.Weighment.sln` succeeded with 0 warnings and 0 errors. Warnings are treated as errors, with `latest-recommended` analyzers.
- `dotnet test` ran 69 tests: 69 passed, 0 failed.
- The desktop shell was launched by hand. It showed its main window, wrote its startup log to `%ProgramData%\MRF.Weighment\logs`, and shut down cleanly.

Delivered:
- Domain:
  - `Weight` (exact decimal), `VehicleNumber` normalization, the `WeighmentTransaction` aggregate (both sequences, gross ≥ tare, cancel with reason, revisions).
  - `SlipNumberFormat` (configurable tokens, reset policies, uniqueness rule across installations).
  - `WeighmentRules` (directions, capture modes, stability, min/max, duplicate vehicles, required fields).
  - Role/permission matrix and `AuditEntry`.
- Application: `WeighmentService` (start, complete, cancel) with permission checks, tenant/site scoping, optimistic concurrency, and the audit and sync-outbox entries written in the same unit of work.
- Desktop: WPF shell with Generic Host DI, Serilog rolling file logs and a global error handler.

Not covered yet: persistence, UI workflows, hardware, printing, sync. Each is covered in its own phase above.

## Phase 2: verification record (2026-11-25)

- `dotnet build` succeeded with 0 warnings and 0 errors.
- `dotnet test` ran 108 tests: 108 passed, 0 failed. That is 39 new tests.

Delivered:
- Domain (`Tenancy/`):
  - `Client`: code, name, address, contact, PNG/JPEG logo, status, licence, operational check.
  - `Site`: code unique per client, time zone, local business date, activation.
  - `Installation`: registered to an active site, with a code used for the `{INST}` slip token.
- `MRF.Weighment.ClientConfiguration` (new project):
  - `ClientConfigurationProfile` holds client defaults plus per-site section overrides.
  - `EffectiveConfiguration` is the resolved set of settings for one site.
  - `ConfigurationValidator` reports every issue at once. For example, it refuses a slip pattern without `{INST}` when a site has more than one installation.
  - `ConfigurationJson` is a versioned, strict JSON format, used both for local storage and for cloud distribution.
- Application:
  - `ClientAdministrationService`: Super Admin registers clients, changes status and licence. Client Admin edits the client's own profile and logo.
  - `SiteManagementService`: create, update and activate/deactivate sites, scoped to the signed-in client.
  - `ConfigurationService`: every change is validated against every active site it affects, and recorded with a revision check, an audit entry (before/after JSON) and a sync outbox item.
  - `ConfigurationSiteRulesProvider`: weighments now take their rules and time zone from the effective site configuration.

Not covered yet:
- Installation registration flow and the user-facing admin screens. These need the local database (Phase 3) and cloud identity (Phase 7).
- Hardware, printer, workflow, sync and backup settings sections. Each is added with its phase.
