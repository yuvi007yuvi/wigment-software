# Development Phases

A phase is marked done only when it builds with zero warnings and all of its tests pass on a real build. Hardware, sync and installer items are only marked tested once they have been run against the real target.

| # | Phase | Status |
|---|---|---|
| 1 | Core application and architecture | **Done** (2026-11-25) |
| 2 | Client and site management | Next |
| 3 | Local database (EF Core + SQLite) and user management | Pending |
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
