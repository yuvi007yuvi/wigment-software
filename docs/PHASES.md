# Development Phases

A phase is marked done only when it builds with zero warnings and all of its tests pass on a real build. Hardware, sync and installer items are only marked tested once they have been run against the real target.

| # | Phase | Status |
|---|---|---|
| 1 | Core application and architecture | **Done** (2026-11-25) |
| 2 | Client and site management | **Done** (2026-11-25) |
| 3 | Local database (EF Core + SQLite) and user management | **Done** (2026-11-25) |
| 4 | Weighment operations (UI + persistence) | **Done** (2026-11-25) |
| 5 | Hardware integration | **Done with simulator** (2026-11-25). The production protocol for each client's indicator is **not yet validated**: it needs the brand, model and manual, and a captured sample |
| 6 | Slip generation and printing | **Done** (2026-11-25). Physical printing not yet tried by a person |
| 6b | WSMS (WeighT360Pro) parity: its UI look and weighing methods | **In progress.** Slices 1–3 done: masters, single-pass method, WSMS look and screens, cabin-agent indicator features. Remaining: Hindi/English, slip lines |
| 7 | Cloud integration and synchronization (Supabase) | Pending. WSMS already uses Supabase, so the existing project can be reused |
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

## Phase 4: verification record (2026-11-25)

- `dotnet build` succeeded with 0 warnings and 0 errors.
- `dotnet test` ran 164 tests: 164 passed, 0 failed. That is 15 new tests.
  - **Upgrade test:** a **file** database at the Phase 3 schema, already holding a provisioned client, is upgraded. The test checks that a pre-upgrade backup was taken and can be read, that the data survived, that the triggers are present, and that sign-in still works.
  - **Trigger regression test:** it fails if any migration leaves the database without its protective triggers.
- **Desktop UI smoke test**, run through Windows UI Automation against a scratch data folder:
  1. Setup and sign-in. The Weighment, Transactions and Masters tabs appear for a Client Admin.
  2. **Masters:** created material `PET` and supplier `W12`.
  3. **Weighment:** entered vehicle `mh 12 ab 1234` with the material, supplier and driver, and captured a first weight of 24560. Slip `S1/2026/A1/00001` was issued, and the vehicle was normalized to `MH12AB1234`.
  4. A second weight of 30000 (above the gross) was **refused** with the gross/tare error.
  5. A second weight of 9870 completed it: gross 24560 kg, tare 9870 kg, **net 14690 kg**. The open list emptied.
  6. **Transactions:** showed "1 weighments · 1 completed · total net 14690 kg".
  7. The app closed cleanly, and its log had no warnings or errors.

Delivered:
- **Master data domain:** `Material` and `Party` (supplier, customer or both), per client.
  - Each can be available at all sites or only at listed sites. They are never deleted, only deactivated.
  - Codes are unique per client.
- **`MasterDataService`:** create, update and activate/deactivate masters (Manage Masters permission). Lists of what is usable at the current site are open to any signed-in user.
- **Weighment validation against masters:** the material must exist, be active and be available at the site. A party must be available, and must be a supplier for inward or a customer for outward weighments.
- **`WeighmentQueryService`:** open weighments are shared by everyone who can weigh, because the second weight is often captured on a different shift. History is limited to the user's own weighments unless they can view the whole site. Other users' completed records come back as NotFound.
- **Storage:**
  - `materials` and `parties` tables, plus foreign keys from weighments.
  - The `AddMasters` and `RestoreWeighmentTriggers` migrations.
  - A list query joining material, party and user names. Vehicle search is a parameterised `LIKE`, and a SQL-injection test covers it.
- **Pre-migration backup:** when an existing database is about to be upgraded, a consistent copy is written to `<data>\backups\pre-migration-<last-applied>-<utc>.db` with `VACUUM INTO` before migrating.
- **Desktop:**
  - A tabbed main window: Weighment (first/second weight, cancel with reason), Transactions (date/status/vehicle filters with a net total), and Masters (materials, suppliers/customers).
  - Tabs follow the user's permissions.
  - Weights use the site's unit (kg/MT) and decimals, and times use the site's time zone and date format.
  - Screens reload after every sign-in, since a different user may have different permissions.

Problems found and fixed during this phase:
- **Lost trigger:** on SQLite, adding a foreign key rebuilds the table, and EF runs that rebuild at the *end* of the migration. That silently dropped the no-delete trigger on `weighment_transactions`, including when the trigger SQL sat in the same migration. The new trigger test caught it. The trigger is now restored by a separate follow-up migration.
- **Half-applied upgrades:** EF warned that the table rebuild toggles `PRAGMA foreign_keys` outside the migration transaction, so a crash during an upgrade could leave a half-migrated database. This is now covered by the automatic pre-migration backup, and the warning is logged at Information level.

Not covered yet:
- **Automatic weight capture** from the indicator (Phase 5). The screen currently takes manual entry only. If a site disables manual entry, the weighment screen shows a notice.
- **Corrections workflow:** a weighment cannot be edited after the fact. It can only be cancelled with a reason. The correction request and supervisor approval flow belongs with audit and transaction control (Phase 9), and the permissions for it already exist.
- **UI for per-site master restrictions and vehicle masters.** The service already supports site restrictions.
- **Slips:** printing and the slip itself come in Phase 6.
- **Message formatting:** the gross < tare error shows weights in the domain's fixed format (`24560.000 kg`), not the site's display format.

## Phase 5: verification record (2026-11-25), simulator first

- `dotnet build` succeeded with 0 warnings and 0 errors.
- `dotnet test` ran 190 tests: 190 passed, 0 failed. That is 26 new tests.
  - The 24 hardware tests were run 4 more times in a row, all passing, to check for timing flakiness.
  - **Real loopback TCP socket tests:** a steady weight streams and becomes capturable. The server hangs up, the app detects the disconnect, then **reconnects automatically** and picks up the new readings. A silent link goes to **NoData** and capture is refused. An unreachable host shows Disconnected with a retry message.
  - **Simulator through the full monitor:** the reading settles, motion after a change blocks capture, and it settles again at the new weight. Negative weights are never capturable.
  - **Parser, splitter and stability unit tests:** these cover frames split across reads, STX/ETX handling, garbage overflow, a second (non-default) frame format, implied decimals, and t/g units.
- **Desktop UI smoke test**, run through Windows UI Automation against a scratch data folder:
  1. With no indicator configured, the live panel showed `----- | No indicator configured – manual entry`.
  2. The **Hardware** tab set Connection to Simulator. After saving, the panel showed `0 | STABLE · Simulator`.
  3. "Drive on" 24560 gave `23740 | MOTION`, then `24560 | STABLE`. **Capture first weight from indicator** issued slip `S1/2026/A1/00001`.
  4. "Drive on" 9870, then capturing immediately, was **refused**: "The weight is not stable yet." After it settled at `9870 | STABLE`, capture completed: gross 24560, tare 9870, **net 14690 kg**.
  5. Switching Connection back to None returned the panel to manual entry. The app closed cleanly, and the log had no warnings.

Delivered:
- **`HardwareSettings` configuration section** (per site, overridable):
  - Connection: None, Simulator, Serial or Tcp.
  - Serial settings: COM port, baud rate, data bits, parity, stop bits. TCP settings: host, port, timeout.
  - **Configurable frame parser:** terminator, a regex with `weight`/`sign`/`status` groups, stable status values, unit on the wire (kg/t/g), and implied decimals.
  - Stability settings: software, indicator flag or both, plus threshold, window and minimum samples. Also a no-data timeout and a maximum reading age.
  - All of it is validated. Older JSON documents without the section still load.
- **`MRF.Weighment.Hardware`** project:
  - Serial, TCP and simulator transports, `FrameSplitter`, `RegexFrameParser` and `StabilityDetector`.
  - `IndicatorMonitor`: background reading, reconnect with exponential backoff (1 s up to 30 s), a no-data watchdog, and a forced reconnect after a long silence.
  - `SimulatedWeighbridge`: approaches the target with swing, settles, and quantizes to a 10 kg division.
  - **No indicator brand or protocol is hard-coded.**
- **Capture safety:**
  - An automatic capture takes its weight from `IndicatorMonitor.TryGetCapturableWeight`, never from the screen text.
  - The reading must be live, stable, non-negative and fresher than the maximum reading age.
  - Automatic captures are stored as `Automatic`/stable. Manual entries are always stored as not stable.
- **`ConfigurationService.SetSiteHardwareAsync`:** requires the Configure Hardware permission, validates the settings, and is audited.
- **Desktop:**
  - Live weight panel: green when stable, amber when moving, grey when there is no data. It shows the connection status.
  - Simulator control panel, shown only in Simulator mode and clearly labelled as not a real weighbridge.
  - **Capture … from indicator** buttons appear only when automatic capture is allowed and an indicator is configured. Manual buttons appear only when manual entry is allowed.
  - **Hardware** settings tab, which lists the COM ports present on the machine.
  - The indicator connection is closed cleanly on exit.

**Not validated yet** (to be done with the client's actual indicator):
- **Serial transport:** compiled, but not run against a COM port, because no physical or virtual serial device was available.
- **Real indicators:** the frame format of any real brand or model. The default pattern matches the simulator only.
- **Request/response indicators:** ones that send only when polled, rather than streaming continuously. These would need a "poll command" setting.
- **Hardware settings scope:** they are currently per **site**. Two PCs at one site with different COM ports would need a per-installation override.

## Phase 6: verification record (2026-11-25)

- `dotnet build` succeeded with 0 warnings and 0 errors.
- `dotnet test` ran 203 tests: 203 passed, 0 failed. That is 13 new tests.
  - The full suite was run **5 times in a row**, all green, after fixing a load-dependent flaky TCP test (see below).
- **Slip rules, against a real database:**
  - An open weighment cannot be printed.
  - The first print is the original. Every later print is a duplicate with the watermark.
  - Prints are recorded with an audit entry (SlipPrinted, then SlipReprinted) and a sync outbox item.
  - `slip_prints` refuses DELETE at the database level.
  - An operator may print the original but is refused a reprint.
  - A stale preview cannot record a second "original".
  - A cancelled weighment prints marked CANCELLED and needs reprint permission.
  - The slip uses the site's unit and decimals (e.g. `14.690 MT`) and the template (thermal layout, title, signatures).
- **Rendering:**
  - The PDF has a valid header.
  - An A4 slip renders as one 210×297 mm page. Thermal slips render at exactly 80 mm and 58 mm width as continuous strips.
  - `CopiesPerPrint` produces one page per copy. A template with every optional section off still renders.
- **Visual check:** sample A4 original, A4 duplicate and 80 mm thermal duplicate images were rendered and inspected.
  - That inspection found a real defect: the A4 DUPLICATE watermark was drawn over the content and **partly hid the net weight**.
  - Fixed: the watermark now sits behind the content. Re-rendered and checked.
- **Desktop UI**, via UI Automation:
  - Completed a weighment and opened **Print slip**. The preview showed "Original", one page.
  - **Save PDF** wrote a valid PDF with the slip number and creator metadata. Both saves were recorded, and the preview switched to "DUPLICATE – print #3".
  - Problem: the Save As dialog defaulted to the user's OneDrive\Documents folder, and the test slip was saved there. It was not automated to that path; the dialog was confirmed on the live desktop. The file was moved to the Recycle Bin.
  - Native dialogs are therefore no longer driven by automation.

**Not verified:**
- **Physical printing:** the Print button opens the Windows print dialog, records the print, and sends page images sized to the printer. This has **not** been run against any printer, including Microsoft Print to PDF and the local Brother printer.
- **Thermal roll printers:** page sizing (one long page at roll width) still needs a test on the actual thermal printer.

Delivered:
- **Slip template (`SlipSettings`)**, per client with site override:
  - Layout: A4, 80 mm or 58 mm thermal.
  - Title, logo on/off, party, driver, remarks and capture-mode sections, footer text, and copies per print (1–3).
  - Reprint watermark text and signature labels (up to 4).
  - All of it is validated.
- **`SlipPrint`:** an append-only record per print or PDF export, with print number, output, printer and user. Triggers block UPDATE and DELETE.
- **`SlipService`:**
  - `PrepareAsync` builds the fully formatted slip, with original/duplicate/cancelled marking.
  - `RecordPrintAsync` records the print with a stale-preview guard, audit and outbox.
  - Permissions: Print Slip for the original; Reprint Slip for duplicates and cancelled slips.
- **`MRF.Weighment.Printing`** (QuestPDF 2026.9.2): `SlipRenderer` produces the PDF and the PNG page images from one document, so preview, print and PDF always match.
  - Thermal slips show a bold `*** DUPLICATE ***` banner, because thermal printers can't print a grey watermark reliably.
  - A4 slips show both the banner and a background watermark.
- **Desktop:**
  - **Print slip** after completing a weighment, and **Preview / print slip** in Transactions.
  - Preview window with Print… and Save PDF….
  - **A print is recorded before output.** If the printer then fails, the next print is a duplicate, which is the safe direction.
- **Shared display formatting:** `DisplayFormat` moved to ClientConfiguration, so the UI and the slips format weights and times the same way.

**Licence decision for the owner:**
- `appsettings.json` → `Printing:QuestPdfLicense` is set to `Community`.
- QuestPDF's Community licence is free only for organisations below the revenue threshold in its licence terms (currently USD 1M annual gross revenue). Above that, a Professional or Enterprise licence must be bought and this value changed.
- The app refuses to start if the setting is missing.

**Flaky test found and fixed:**
- `Tcp_indicator_is_read_then_reconnected_after_the_link_drops` failed once in a full run under CPU load.
- **Cause:** the test sent a fixed burst of frames and then waited. Under load the frames arrived coalesced with near-identical timestamps, so the time-window stability check could not pass before the data stopped.
- **Fix:** the TCP tests now stream continuously until their condition holds, as a real indicator does. The monitor itself was not changed.

**Other limits:**
- **Fonts:** slips use QuestPDF's built-in font (Latin script). Names in Devanagari or other scripts will need a bundled font registered before go-live.

## Phase 6b: WSMS parity (decided 2026-11-25)

**Decision (owner):** port the existing WSMS / WeighT360Pro product's UI look and weighing methods into this .NET app. Keep the new core (exact weights, audit, offline sync, slips). Both weighing methods are supported, chosen per site in configuration and not by client name. The WSMS repo itself is reference only. Its CLAUDE.md pushes every commit to production, so nothing is changed there.

**What WSMS does differently, and how this app handles it:**

| WSMS | This app |
|---|---|
| Weights stored as `Float` | Exact grams |
| Slip number = "last + 1" (collides under concurrency/offline) | Per-installation counters committed with the weighment |
| Delete-slip endpoint | Weighments can't be deleted; cancel with a reason, plus audit |
| Client names in code (recity, aligarh, urban, ecostan) | Labels and methods come from configuration |

### Slice 1: masters and single-pass method (done)

- `dotnet build` succeeded with 0 warnings. `dotnet test` ran 213 tests: 213 passed, 0 failed. That is 10 new tests, all against real SQLite.
- **Masters:**
  - `VehicleType`, with an optional default tare.
  - `Vehicle`: number (normalized, unique per client), type, driver, mobile, owner, stored tare, and the time the tare was recorded.
  - `Source` (with location) and `Destination` (one client-wide default, listed first).
  - `FleetService` handles CRUD for these, with audit and the Manage Masters permission.
- **`WeighmentRules.Method`** is `TwoPass` (default) or `SinglePassStoredTare`, plus `AllowTareOverride`. A site uses only its configured method; the other is refused with `rules.method`.
- **`WeighmentService.RecordSinglePassAsync`:**
  - Gross comes from the indicator (or manual entry). Tare is the vehicle's stored tare, else its type's default.
  - An authorised operator can override the tare. That needs Enter Manual Weight and the site's allowance.
  - It creates a completed weighment in one step.
  - No tare available means the weighing is refused, and no slip number is used up. Gross below the tare is also refused.
  - The tare reading is recorded as `StoredTare`, and the slip shows "Stored tare".
- **Two-pass:** it can now reference a registered vehicle. The number is taken from the master, and driver details default from it. Source and destination are recorded on both methods.
- **Storage:**
  - New tables `vehicle_types`, `vehicles`, `sources` and `destinations`.
  - `weighment_transactions` gains `vehicle_id`, `source_id`, `destination_id` and `method`, added with `ALTER TABLE ADD` only.
  - These have **no database foreign keys on purpose**, because an FK would force a SQLite rebuild that drops the protective triggers. The service validates the references instead.

### Slice 2: WSMS look and screens (done)

- `dotnet build` succeeded with 0 warnings. `dotnet test` ran 213 tests: 213 passed.
- **UI walkthrough** via UI Automation, against a scratch data folder with no native dialogs. The app's own window was captured with `PrintWindow` for visual review.
  1. Created vehicle type TIPPER (default tare 6500) and vehicle MH12AB1234 (stored tare 9870), source Ward 12, destination MRF line 1 (default), and material PET.
  2. **Settings:** method set to Single pass. **Hardware:** Simulator.
  3. **Weighment:** picked the vehicle, and Vehicle Info showed tare **9870 kg** from the master. The simulator settled at 24560 STABLE. Weight Summary showed net **14690 kg**.
  4. **SAVE & PRINT SLIP** opened the slip preview ("Original"). The weighment completed at gross 24560, tare 9870, net 14690.
  5. **Slip History** showed 1 completed weighment, total net 14690 kg. The app closed cleanly, and the log had no warnings.
- **Screenshots reviewed.** Fixes made after reviewing them:
  - The vehicle-type filter showed blank; it now shows "All types".
  - The status dot was red when no weighbridge was configured; it is now grey.
  - The weighment page opened scrolled down; it now always opens at the top.

Delivered:
- **Theme** (`Themes/Theme.xaml`): the WeighT360Pro palette (green-50 to green-100 sidebar, green-600 accents, slate text, white cards), rounded inputs and buttons (Primary/Navy/Amber/Danger), and data-grid styling.
- **Shell:**
  - Sidebar with the product logo, product name, client badge with licence days left, and navigation filtered by permissions: Weighment, Slip History, Vehicles, Vehicle Types, Materials, Sources, Destinations, Settings, Hardware.
  - The sidebar can collapse. Logout is in the footer.
  - Breadcrumb header with the user's name, role and avatar initial.
  - Bottom status bar: cloud sync on the left, weighbridge on the right.
- **Weighment screen**, WSMS layout:
  - Left: Weighment Entry with direction, sequence (two-pass), vehicle type filter, searchable vehicle, unregistered vehicle number (two-pass only), driver, material, source, destination (default preselected), supplier/customer, remarks, a manual weight box, and a tare override (single pass).
  - Right: live weight with zero-padded digits and CONN/READ/STAB/DISC lamps, an under-zero warning, a Manual tick box, the simulator panel, Vehicle Info and Weight Summary cards, and **SAVE & PRINT SLIP** (single pass) or **STEP 1 / STEP 2** (two pass).
  - After a weighment completes, the slip preview opens straight away, as in WSMS.
- **Master pages:** Vehicles (with stored tare), Vehicle Types (default tare), Sources, Destinations (default).
- **Settings page:** weighing method, tare override, manual and automatic entry, and require-stable. Saved as a site override (Manage Client Settings permission).
- **Branding:** product name `WeighT360Pro` (configurable in `appsettings.json`) and product logo. Client names and logos still come from the client record and configuration.

### Slice 3: indicator features from the WSMS cabin agent (done)

- `dotnet build` succeeded with 0 warnings. `dotnet test` ran 228 tests: 228 passed. That is 15 new tests. The full suite was run 4 times in a row, all green.
- **UI check:** Diagnostics showed "Receiving · Simulator" and 8 rows of raw frames (text and hex). The app closed cleanly, and the log had no warnings.
- **The COM scan was not run on a real port.** This PC has no COM ports, and scanning opens every serial port on the machine. The scanner is covered by tests with simulated ports instead: one streaming at 4800 baud, one in use, one in demand mode and one silent.

Delivered (ported from `backend/scripts/weighbridge_agent.js`):
- **Poll command** with an interval, for demand/print-mode indicators. The monitor sends it while connected, and a failed write triggers a reconnect.
  - **Safety:** single-letter commands that could zero, tare, clear, hold or change the unit or mode (Z T C H K U N M, any case) are refused by validation and never used by the scanner.
- **DTR/RTS** are raised by default and configurable. The agent learned that USB-serial cables often stay silent without them.
- **Reversed digits** option, for indicators that send "=0021000" meaning 1200.
- **Multiple frame terminators:** the terminator setting accepts alternatives separated by `|`. A preset splits on CR, LF, STX or ETX, like the agent does.
- **Generic frame preset:** the first signed number in each frame.
- **Clear port errors:** "COMx is in use by another program…" and "COMx does not exist on this PC…", as the agent explains them.
- **Raw log:** the last 60 raw chunks (time, printable text, hex) are kept for the **Diagnostics** page.
- **`ComPortScanner`:**
  1. Listens on each port at 9600, 2400, 4800, 1200 and 19200 baud. A busy or missing port is reported once, not retried at every baud.
  2. Picks the combination with the most readable weights.
  3. If every port is silent, tries the agent's safe request commands.
  4. **Use selected** saves the found port, baud and command with the generic frame format.
  - The live connection is paused during a scan, because a port can only be opened once.
- **Simulator demand mode** (answers only when polled), so the poll path is tested end to end.
- **UI:**
  - **Diagnostics** page: live raw data, plus Scan COM ports, Cancel and Use selected.
  - **Hardware** page: DTR/RTS, reversed digits, poll command and interval, and a "Generic format" preset.

**Not ported, deliberately:** the agent's *deep scan* (every baud × 6 serial formats × 4 DTR/RTS states × 3 flow-control modes × ~60 commands, which takes many minutes). It is the last-resort tool and can be added if the normal scan isn't enough in the field.

### Remaining slices

1. ~~Weighbridge agent features~~ (done above).
3. **Hindi/English UI switch** (WSMS has i18n).
4. **Slip:** add vehicle type, source and destination lines.

## Phase 7: cloud sync, verification record (2026-11-26)

**Built and tested here:** 251/251 tests pass, with 0 warnings. **Not tested against a real Supabase project:** the SQL in `supabase/migrations/20261125000001_w360_sync.sql` has not been run anywhere yet, and no live upload has happened.

Design:
- **Separate `w360` schema.** It sits beside the live WSMS `public` tables and never touches them.
  - A generic `w360.documents` table, keyed by (client_id, entity_type, entity_id), plus history, conflicts and heartbeats.
  - RLS is on with no policies, so direct table access through the API is denied.
- **Access only through `SECURITY DEFINER` RPCs:**
  - `w360_sync_upsert`, `w360_pull_configuration`, `w360_heartbeat`.
  - The tenant comes from the JWT `app_metadata` (role `installation`, client_id, site_id, installation_id), never from the request body.
- **Each installation signs in with its own Supabase Auth account** (password grant, then refresh tokens).
  - The desktop stores the URL, the anon/publishable key, the email and the password, encrypted with DPAPI (machine scope) in `cloud.credentials`.
  - **Service-role keys** (`sb_secret_…`, or a JWT with `role: service_role`) and plain `http` are refused.

Engine (`SyncEngine`, background loop every 30 s; **Sync now** wakes it):
- **Outbox upload:**
  - Queued changes are coalesced per record, and the current state is sent once with its revision and a SHA-256 payload hash.
  - The cloud answers in one of four ways:
    - **Applied or duplicate:** the item leaves the outbox. Re-sending is idempotent.
    - **Conflict:** the cloud keeps both versions, and a local `sync_conflicts` row is shown in the status.
    - **Rejected:** the item stays queued, with per-item backoff (1 min doubling to 1 h) in `sync_deliveries`.
  - A change made during an upload stays queued.
- **What stays on the PC:** users are sent without their password hash, and the client logo is not uploaded.
- **Audit entries** upload in (time, id) order after a watermark.
- **Configuration pull:** a newer cloud revision is applied locally and audited ("Received from cloud"). If local configuration changes are still uploading, the local version is kept and a conflict is recorded.
- **Offline:** if the network fails, everything stays queued, and the loop backs off from 30 s up to 10 min.
  - The status bar shows "Cloud Online (Synced hh:mm)", "Cloud Offline (N pending)" or "Cloud sign-in refused".
- **Settings → Cloud Sync page:**
  - Shows the client, site and installation ids that the Super Admin needs.
  - Holds the credentials, with **Save & test**: settings are saved only if a sign-in and heartbeat succeed.
  - Also has **Sync now** and **Remove account**.

Local schema: the `AddSyncState` migration adds `sync_status`, `sync_conflicts` and `sync_deliveries`. `sync_outbox` is unchanged, and there is no table rebuild.

Tests:
- The engine is tested against real SQLite with a fake cloud: not configured, upload/clear/no resend, coalescing, conflict, rejection and backoff, offline then recovery, not authorised, config pull, and config conflict.
- `SupabaseSyncClient` is tested against a stubbed HTTP handler: sign-in, bearer token, token reuse, refresh on 401, wrong password, 5xx.
- Also covered: key validation, and a DPAPI round trip.

**To go live (needs the user):** see `supabase/admin/README.md`.
1. Run the SQL in the Supabase SQL Editor.
2. Create one auth user per installation, and set its `app_metadata` to the ids shown on the Cloud Sync page.
3. Enter the URL, the anon key, the email and the password on the cabin PC.

**Not yet done:** a conflict review screen, importing the existing WSMS data, and a cloud monitoring dashboard.
