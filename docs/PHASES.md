# Development Phases

A phase is marked done only when it builds with zero warnings and all of its tests pass on a real build. Hardware, sync and installer items are only marked tested once they have been run against the real target.

| # | Phase | Status |
|---|---|---|
| 1 | Core application and architecture | **Done** (2026-11-25) |
| 2 | Client and site management | **Done** (2026-11-25) |
| 3 | Local database (EF Core + SQLite) and user management | **Done** (2026-11-25) |
| 4 | Weighment operations (UI + persistence) | Next. Needs materials and supplier/customer masters |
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

## Phase 3: verification record (2026-11-25)

- `dotnet build` succeeded with 0 warnings and 0 errors.
- `dotnet test` ran 149 tests: 149 passed, 0 failed. That is 41 new tests.
  - 28 of the new tests run against **real SQLite** (in-memory, with the real migration applied). They cover persistence, slip counters, triggers, concurrency, tenant isolation, sign-in and user management.
  - One test fails if the EF model has changes that no migration captures.
- **Desktop UI smoke test**, run through Windows UI Automation against a scratch data folder (`MRF_WEIGHMENT_DATA_DIR`), not `%ProgramData%`:
  1. The first run showed **Set up this installation**. The form was filled in and accepted.
  2. **Sign in** with a wrong password showed "Invalid username or password." The correct password opened the main window.
  3. The main window status bar showed the user, role and site.
  4. Restarting went straight to **Sign in**, because provisioning was persisted. **Exit** closed the app.
  5. The application log had no warnings or errors.

Delivered:
- `MRF.Weighment.LocalDatabase` (EF Core 10.0.15 + SQLite):
  - `WeighmentDbContext` and the `InitialCreate` migration.
  - One repository class implementing every persistence port.
  - Unit of work that clears pending changes after a failed save and maps concurrency and constraint failures to application errors.
  - WAL journaling enabled at startup.
- **Tamper protection:** SQLite triggers make `audit_entries` append-only and block deleting `weighment_transactions`. The DbContext enforces the same rules.
- **Slip counters:** each counter is a row per site, installation and period. It is committed in the same transaction as the weighment, so an unsaved weighment never uses up a number. Periods follow the site's time zone, so the year rolls over at local midnight.
- `MRF.Weighment.Security`: PBKDF2-HMAC-SHA256 password hashing.
  - 600,000 iterations, a random salt per password, and constant-time comparison.
  - The hash format records its parameters, and an older, weaker hash is upgraded when that user next signs in.
- **Users:** a `User` entity with role and site restrictions, and lockout state that stays local to the installation.
- **Security settings:** a client-wide `SecuritySettings` section covers password length, lockout and per-role permission overrides. It refuses to give platform permissions to any client role, and it refuses to remove the user-management rights a Client Admin needs.
- **Use cases:**
  - `AuthenticationService` handles sign-in and sign-out. Unknown users and wrong passwords give the same message, and every attempt is audited. It also enforces lockout, site restrictions and client/licence/installation status, and forces a password change when required.
  - `UserManagementService` creates and edits users, resets passwords, and activates or deactivates accounts. Nobody can assign a role above their own, and nobody can demote or deactivate themselves.
  - `InstallationProvisioningService` handles one-time first-run setup and loads the installation's identity at each startup.
  - `SlipNumberAllocator` turns the site's slip settings, the site code and the installation code into the slip number.
- **Desktop:**
  - One shared composition root (`AddWeighmentApplication`).
  - First-run setup, sign-in and forced password change windows.
  - Each UI action runs in its own scope, i.e. its own unit of work.

Decisions to revisit in Phase 7:
- **Licence:** local provisioning records the licence as *Active, no end date, 1 installation*. Cloud registration will replace it with the licence the cloud issues.
- **IDs:** client, site and installation ids are generated locally. Phase 7 registration must use cloud-assigned ids instead, which means provisioning from a registration package.

Not covered yet:
- User-management screens. The services exist and are tested; the screens come with the admin UI.
- Encrypted storage of cloud credentials (Windows DPAPI). This is Phase 7, since no cloud credentials exist yet.
- Permissions on the data folder (`%ProgramData%\MRF.Weighment`). The installer sets these in Phase 10.
