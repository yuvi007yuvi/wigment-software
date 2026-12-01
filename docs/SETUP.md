# WeighT360Pro (MRF Weighment): Setup guide

This guide covers a new weighbridge PC, from install to the first weighment. Follow the steps in order.

| Step | Who | Time |
|---|---|---|
| 1. Install the app | Site IT | 5 min |
| 2. First-run setup | Site admin | 5 min |
| 3. Connect the weighbridge indicator (auto-detect) | Site admin | 5–15 min |
| 4. Weighing settings and masters | Site admin | 15 min |
| 5. Cloud sync (optional) | Super Admin + site admin | 10 min |
| 6. Test weighment and go-live checks | Site admin | 10 min |

---

## 1. Install the app

**PC requirements:** Windows 10 or 11 (64-bit). You need a free COM port for the indicator, either a built-in RS-232 port or a USB-to-serial cable. Have the cable's driver installed. A printer (thermal or A4) is optional.

**Option A: installer (recommended for sites).**
1. Download `MRFWeighment-win-Setup.exe` from [GitHub Releases](https://github.com/yuvi007yuvi/wigment-software/releases/latest).
2. Run it. It installs for the signed-in Windows user, adds Start menu and desktop shortcuts, and opens the app. .NET doesn't need to be installed.

**Automatic updates.** An installed copy checks GitHub for a new version at startup and every 6 hours, and downloads it in the background. The status bar then shows **New version ready: x.y.z** with a **Restart to update** button. Nothing restarts on its own:
- press **Restart to update** when no weighment is in progress; the app closes, updates and opens again in a few seconds; or
- carry on working. The update installs silently the next time the app is closed.

Your data in `%ProgramData%\MRF.Weighment\` is kept. The database upgrades itself on the next start, and takes a backup first. PCs that installed v0.2.0 from the zip need to run Setup.exe once; after that they update themselves.

`MRFWeighment-win-Portable.zip` is a no-install copy for testing. It does not update itself.

**Releasing a new version (developers):** update `<Version>` in `Directory.Build.props`, push, then push a tag. GitHub Actions tests, builds and publishes the release. Installed PCs pick it up within 6 hours.

```powershell
git tag -a v0.4.0 -m "v0.4.0"; git push origin v0.4.0
```
3. Optional: right-click the exe and choose **Send to → Desktop (create shortcut)**.

**Option B: build from source (developers).** You need the .NET 10 SDK.

```powershell
dotnet test MRF.Weighment.sln
```

```powershell
dotnet publish src/MRF.Weighment.Desktop -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -o dist\MRF.Weighment
```

To run the app straight from source:

```powershell
dotnet run --project src/MRF.Weighment.Desktop
```

**Where data lives:** `%ProgramData%\MRF.Weighment\` holds the database `weighment.db`, the `logs\` folder and `backups\`. Include this folder in the PC's backup.

> **Testing without touching real data:** set `MRF_WEIGHMENT_DATA_DIR` to a scratch folder before you start the app. Test data then never mixes with a real installation:
> ```powershell
> $env:MRF_WEIGHMENT_DATA_DIR = "C:\Temp\weighment-test"; dotnet run --project src/MRF.Weighment.Desktop
> ```

---

## 2. First-run setup

The first time the app starts, it shows the **Setup** screen. Fill in:

- **Client:** code, name, address, phone and email.
- **Site:** code, name and **time zone**. Check the time zone; slips and reports use it.
- **Installation code:** a short code for this PC, such as `A1`. If a site has more than one weighbridge PC, give each one a **different** code. Slip numbers include it, so two offline PCs never issue the same slip number.
- **First administrator:** username, display name and password.

Setup has three steps (Client, Site and installation, First administrator). Press **Auto fill** on any step to fill the blank fields: codes are made from the names, the country is taken from Windows, the time zone and computer name from this PC, and the installation code is `A1`. On the last step it also generates a strong password and shows it once, so write it down. Anything you have already typed is kept. Placeholders such as "To be updated" and phone `0000000000` should be replaced with real details.

Press **Next** through the steps, then **Set up**, then sign in as that administrator.

---

## 3. Connect the weighbridge indicator

### 3a. Physical connection
1. Connect the indicator's serial output to the PC.
2. Open **Device Manager → Ports (COM & LPT)** and note the COM port, such as `COM3`. If no port is listed, install the USB-serial driver.
3. In the indicator's setup menu, set the serial output to **Continuous** if it has that option. Most indicators are easiest to use this way. Demand mode also works (see below).

### 3a-2. Automatic search
The app looks for the indicator by itself. While an administrator is signed in and no indicator is set up (or a serial one sends nothing for 30 seconds), it scans the COM ports and saves the one that gives readable weights. The Weighment page's live-weight panel says "Looking for the weighbridge on the COM ports…", then "Weighbridge found on COMx @ speed and connected." It tries again every 15 minutes while the problem lasts. Turn it off with **Hardware → Find the indicator automatically**. A simulator or a network (TCP) indicator is never searched for.

If nothing is found, check the cable (some indicators need a crossed, null-modem cable), the indicator's serial output (set it to continuous if it has the option), and use the manual scan below.

### 3b. Auto-detect the port and baud rate (recommended)
1. Go to **Diagnostics** (left menu).
2. If possible, put a load on the weighbridge, or have a person stand on it. A non-zero, changing weight makes detection more reliable.
3. Press **Scan COM ports**. The scanner:
   - pauses the live indicator connection, because a COM port can only be opened once;
   - listens on **each COM port** at **9600, 2400, 4800, 1200 and 19200 baud**, about 3 s each, and picks the combination that gives clean weight readings;
   - if every port is silent (a demand-mode indicator), sends common safe "send weight" requests (`P`, `R`, `W`, `S`, `Q`, `ENQ`, `SI`, `READ` and others). **Commands that could zero, tare or clear the indicator are never sent.**
4. When it finishes, the summary shows, for example, *"Weighbridge found on COM3 @ 9600 (listen). Sample weights: …"*. Check that the sample weights match the indicator's display.
5. Select that row and press **Use selected**. The port, baud rate, any request command and a generic frame format are saved for this site, and the live connection restarts.
6. Open **Weighment** and check that the live weight follows the indicator.

**If the scan finds nothing:**
- Check the cable. Some indicators need a null-modem (crossed) cable.
- Set the indicator's output to **Continuous**, or look up its request command in the manual.
- Look at **Raw indicator data** on the same page. If bytes arrive but no weight is parsed, the indicator uses an unusual format (see 3c).
- In **Hardware**, try turning on **Raise DTR** and **Raise RTS**. Many USB-serial cables send nothing until these are on.
- Close any other program that holds the COM port, such as an old weighbridge program or a terminal app.

### 3b-2. Tests for a silent indicator (Diagnostics)
If the live weight stays at dashes ("waiting for data"), use these on **Diagnostics**. The **Raw indicator data** box at the top shows every byte the indicator sends, with a count.

- **Check port and lines:** opens the chosen port and watches it for 5 seconds. It shows the signal lines (CTS, DSR, carrier) and any bytes that arrive. A 3-wire cable does not carry the signal lines, so "off" proves nothing by itself.
- **Loopback test:** unplug the indicator cable, join pins 2 and 3 of the PC's 9-pin connector with a paperclip, and press the button. A pass means the PC's port and the app work, so the fault is the cable or the indicator's serial output. A fail points at the PC port, the join, or the wrong COM port.
- **Deep scan:** a slower, wider scan (several minutes) that listens with other data formats (7 data bits with even or odd parity, 8 with even parity), other handshake settings, and 38400, 57600, 115200, 300 and 600 baud. It sends nothing. If bytes arrive but cannot be read as a weight, the table says so: send a photo of it and of the Raw indicator data, and the indicator's format can be added.

### 3c. Manual settings (Hardware page)
Use **Hardware** to fine-tune what the scan set, or to enter everything by hand:
- **Connection:** Serial, TCP/IP (for network indicators) or **Simulator** (training, or testing with no scale).
- **Serial:** COM port, baud rate (1200 to 115200), data bits, parity, stop bits, DTR/RTS.
- **Frame format:** use *Generic format (first number)* for most indicators. If yours sends something unusual, capture a few frames from Diagnostics and enter a custom pattern. Also set the unit, implied decimals, and *digits reversed* (for indicators that send e.g. `=0021000` meaning 1200).
- **Demand mode:** the request command and how often to send it (ms). Single letters that could zero or tare (Z, T, C, H, K, U, N, M) are refused.
- **Stable weight detection:** software (spread threshold in kg over a time window), the indicator's own stable flag, or both.

Press **Save hardware settings**.

---

## 4. Weighing settings and masters

1. **Settings:** choose the weighing method, which is two-pass (gross then tare, or the reverse) or single-pass with a stored tare. Also choose the weighment screen layout and the slip options for this site.
2. Add the masters on the matching menu pages: **Vehicles** (with stored tare, if you use single-pass), **Vehicle types**, **Materials**, **Sources** and **Destinations**.
   **Faster: import from a spreadsheet.** Keep one Excel or CSV sheet per project and load it on every PC from **Project Data** (left menu): vehicles (number, type, driver, mobile, owner, tare), waste types, locations/sources, destinations and vehicle types. Choose what to import, press **Save blank template…** to get the column headings, fill it in Excel, then **Import**. Rows that already exist are skipped, so you can import the same file again, and rows with problems are listed with their row number.
3. **Users and roles.** Open **Users** to add the people who will weigh: username, name, role, the sites they may work at (none ticked means all sites) and a temporary password (use **Generate**). They must change it at their first sign-in. Open **Roles** to see or change what each role may do, restore a built-in role's defaults, or create your own roles such as "Gate Supervisor" (a level of Operator or Supervisor decides who can manage it). A role that still has users cannot be deleted. Changes apply when a person next signs in. Operators see only the screens their role allows.

---

## 5. Cloud sync (optional)

The app is offline-first. Weighments are always saved locally and uploaded when the internet is available.

**Super Admin, once per Supabase project:** in the Supabase **SQL Editor**, run these two files in order. Both are safe to run again.
1. `supabase/migrations/20261125000001_w360_sync.sql`
2. `supabase/migrations/20261126000001_w360_enrollment.sql`

**One-time Supabase setting:** under **Authentication → Sign In / Providers → Email**, turn **off** "Confirm email". This lets a PC create its own cloud login. That login has no rights until its code is used.

**Per PC (the easy way):**
1. Super Admin: open the web console (`web/admin`), go to **Registration codes**, pick the company (or choose a new company), and press the code button. Copy the **activation code**.
2. At the PC: open **Cloud Sync → Quick connect**, paste the code and press **Connect**.

That's all. The PC creates its own login, registers itself and starts syncing. The code carries the project URL and the public key, so nothing else is typed. A code works once and expires in 7 days.

**Manual setup (advanced, only if Quick connect cannot be used):** create a Supabase Auth user for the PC (*Auto Confirm User* on), make a one-time code in the SQL Editor with `select w360.new_enrollment_code();` (or with a client uuid for an existing client), then on the PC open **Cloud Sync → Advanced** and enter the project URL, the **anon / publishable** key (never `service_role`), the login, and the code.

The manual registration method, plus monitoring and revoking a PC, is described in [supabase/admin/README.md](../supabase/admin/README.md).

---

## 6. Test weighment and go-live checks

1. **Training without a scale:** in **Hardware**, set Connection to **Simulator**. The live panel then has buttons that put a simulated truck on or off the scale. Use them to practise a complete weighment and print a slip. **Switch back to Serial before going live.**
2. **Real test:** weigh a vehicle with a known weight, or a test load. Compare the reading on screen, on the indicator display and on the printed slip.
3. Check the slip: the slip number format, site name, date/time (correct time zone), vehicle, material, source/destination, and gross/tare/net.
4. The first print of a slip is the **original**. Any reprint is marked **duplicate**. This is expected.
5. If cloud sync is set up, confirm the test weighment appears in the cloud. In the Supabase SQL Editor: `select * from w360.installation_heartbeats;`
6. Disconnect the indicator cable for a moment. The live panel should show **No data**, then reconnect by itself when you plug the cable back in.

### Go-live checklist
- [ ] Live weight matches the indicator display (empty and loaded)
- [ ] Weight turns *stable* only when the weight has settled
- [ ] Connection is **Serial / TCP**, not Simulator
- [ ] Each PC at the site has a unique installation code
- [ ] Printer prints a readable slip
- [ ] `%ProgramData%\MRF.Weighment\` is included in the PC's backup
- [ ] Operators have their own accounts (no shared admin login)

## Troubleshooting

| Problem | What to check |
|---|---|
| No COM ports listed | USB-serial driver. Check Device Manager → Ports. |
| Port "in use" or "access denied" | Another program holds the port. Close it, or restart the PC. |
| Weight jumps or shows garbage | Wrong baud rate or parity. Run **Scan COM ports** again. |
| Weight never turns stable | Raise the stability threshold, or lower the window, in Hardware. |
| Weight is 10× or 100× off | Set **Implied decimals** and **Unit** in Hardware. |
| Cloud: "sign in first" / unauthorized | Check the email, password, anon key and registration code. Ask the Super Admin whether the code was used or expired. |
| Anything else | The logs are in `%ProgramData%\MRF.Weighment\logs\`. Send the latest log to support. |
