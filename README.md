# IX Auto Backup

A free, native Windows backup application in the spirit of **Cobian Backup / Cobian Reflector**:
scheduled file & folder backups with full/incremental/differential runs, mirror sync,
ZIP compression, AES-256 encryption, and a system-tray companion.

Built with **C# / .NET 8 / WPF**.

## Features

| Feature | Details |
|---|---|
| Backup types | **Full**, **Incremental** (changed since last run), **Differential** (changed since last full), **Mirror** (one-way sync with optional delete of removed files) |
| Scheduling | Manual, every N minutes, every N hours, daily at HH:mm, at application startup — checked every 30 s |
| Compression | ZIP archive per run (`yyyyMMdd_HHmmss_type.zip`) |
| Encryption | AES-256-CBC whole-archive container (`.ixb`), PBKDF2-SHA256 key derivation (200k iterations) |
| Decryptor | Standalone **IX Backup Decryptor** (`IXBackupDecryptor.exe`) — opens `.ixb`/`.zip` archives without the main app or a licence: browse or drag-drop, password with reveal, per-phase progress (streaming decrypt → extract), Cancel with cleanup, optional keep-decrypted-.zip; the password never leaves the machine |
| Tray app | Minimize-to-tray, tray menu (open / run all / exit), optional **Start with Windows** (HKCU Run key, launched with `/hidden` so it boots straight to the tray) |
| Run control | **Pause/Resume** and **Stop** buttons for running tasks — checked between 1 MB chunks, so stop is responsive even on huge files; a stopped run leaves no partial dated folder behind |
| Task clone | **Clone** button — duplicates the selected task with a fresh Id and a "(copy)" name; sources and schedule are deep-copied, so editing the clone never touches the original |
| Check data | **Check Data** button — verifies every file the task's state records against the destination (folder runs, ZIP and encrypted `.ixb` archives; archives are decrypted to a temp file first), reports missing / wrong-size / unreadable files plus how many source files changed since the last run — what the next run would copy |
| Scheduled verify | Per-task **Verify** schedule — *Never / After every run / Once a day / Once a week*: re-runs the Check Data verification automatically after the backup (daily/weekly checks fire shortly after app start, then on schedule) and reports the outcome |
| Failure alerts | A failed run — or a verification that finds problems — pops a **desktop notification** balloon from the tray icon |
| Restore | **Restore** button opens the restore wizard: pick a task's dated/fixed/mirror folder or any `.zip`/`.ixb` archive, put files back **to their original locations** (mapped through the recorded snapshots) or into any chosen folder; overwrite control, password prompt for `.ixb`, live progress and a problem list |
| Volume Shadow Copy | **Use Volume Shadow Copies** takes a real volume snapshot before the run (PowerShell `Win32_ShadowCopy`, elevated mode) so open/in-use files are backed up consistently; without admin it falls back to live files and says so in the log |
| Remote copy | Optional **post-run upload** to an **S3-compatible** bucket (AWS S3, Backblaze B2, MinIO, Cloudflare R2 — hand-rolled SigV4, virtual-host or path-style) or **FTP/FTPS**; identical remote objects are skipped by size check, credentials stored in tasks.json; the local copy stays the one Check Data verifies |
| Run reports | Per-task **Report** format — *None / HTML / CSV / HTML + CSV*: a styled report for every run (files, data written, duration, errors, verification + upload results) in `<task>\reports\`; failed runs get a report too |
| Auto-update | Checks **GitHub Releases** ~25 s after start and once a day (plus tray menu → **Check for updates**), downloads the matching `IXAutoBackup-x64/x86.exe`, verifies size + SHA-256, swaps it in without admin rights and restarts — waiting for any running backup to finish first; portable installs get a link to the releases page |
| Progress | Live **percentage status** in the task list: the badge reads `Running 45%` / `Paused 62%` and a thin bar fills underneath — driven by bytes copied (file count when the selection is empty), reported on every completed percent or at least 3×/s so the readout stays live during one huge file; a **MB/s speed readout** sits next to the bar (hidden while paused) and the log gets a line every 10% |
| Speed limit | Optional per-task **copy speed cap in KB/s** (General tab, `0` = unlimited). The engine keeps a running byte budget and sleeps only what is owed between 1 MB chunks, so the average stays at the cap instead of bursting; sleeps are sliced at 100 ms with a control check so Pause/Stop stay instant |
| Task editor | Cobian-style dialog: **left category sidebar** (General / Files / Schedule / Archive / Verify / Remote) with a **live banner** showing the task name, grouped settings cards, and backup-type radios; validation jumps to the section that needs fixing |
| General options | Cobian's five checkboxes: **Enabled**, **Include subdirectories**, **Create new separated backups**, **Use archive attributes**, **Use Volume Shadow Copies** (real snapshot when elevated, live-file fallback otherwise) |
| File extension filters | General tab lists for **Include only** / **Do not include** extensions (e.g. `.docx`, `*.pdf`, `txt` — comma or space separated). Applied during the source scan, exclusion always wins; empty include = every file |
| Change detection | Size + mtime snapshot by default; **Use archive attributes** switches delta backups to the `FILE_ATTRIBUTE_ARCHIVE` bit and clears it after a successful copy |
| Groups | Optional **group** per task — shown as its own column in the task list, picked from existing groups (or typed free-form) in the editor |
| Branding | ixsystems.in logo as the executable and window icon (`app.ico`, multi-size 16–256 px) + **ixsystems.in** website link in the tray menu |
| Look & feel | **Light (white) theme** throughout — task list, task editor, license dialog and title bars, with the red ixsystems.in accent; **red-bordered buttons with bold text** and dark-black fonts |
| Licensing | 30-day trial (all features), then a lock screen; when the trial ends a **Trial expired pop-up** appears — at start-up (even when started hidden) and the day it expires — with one-click key entry and a Get-a-license link; RSA-256-signed offline license keys valid for **365 days**; About/License dialog with activate/deactivate |
| State | Per-task `state.json` stores file snapshots (size + mtime) that drive incremental/differential selection |
| Logging | On-screen log + daily log files in `%APPDATA%\IXAutoBackup\logs\` |

Destination layout per task:

```
<destination>\<task name>\
    state.json              # snapshots + last run info
    20261216_093000_full\   # dated run folders (plain copies)
    20261216_093000_full.zip / .ixb
    mirror\                 # mirror-mode target
    reports\                # HTML / CSV run reports (when enabled)
```

## Build & run

Requires the **.NET 8 SDK** (installed per-user at `%LOCALAPPDATA%\Microsoft\dotnet` if not present).

```powershell
dotnet build IXAutoBackup.sln
dotnet run --project src\IXAutoBackup.App
```

Smoke tests (engine + scheduler + licensing + extractor + clone + data check + destination self-healing + update channel + run reports + restore + SigV4/S3 upload + VSS, 273 checks) and UI checks (115 —
loads every window (including the restore wizard and trial-expired pop-up), drives the six-section task editor, and renders each window to
PNG for visual verification):

```powershell
dotnet run --project tests\IXAutoBackup.SmokeTest
dotnet run --project tests\IXAutoBackup.UiCheck
```

Publish a self-contained executable:

```powershell
dotnet publish src\IXAutoBackup.App -c Release -r win-x64 --self-contained true
dotnet publish src\IXAutoBackup.Decryptor -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true
```

## Publishing an update

Every installed copy checks [GitHub Releases](https://github.com/mpatelgroup/ix-auto-backup/releases)
~25 s after start and once a day (or tray menu → *Check for updates*), downloads the
matching exe, verifies its SHA-256, swaps it in without admin rights and restarts —
never interrupting a running backup. To ship a new version:

1. Bump `<Version>` in `src\IXAutoBackup.App\IXAutoBackup.App.csproj` (and the decryptor).
2. Run both test suites (SmokeTest, UiCheck) and fix anything red.
3. Publish single-file builds for **both** architectures and stage the release assets —
   the updater picks the asset named for the machine, so the names are part of the contract:
   * `IXAutoBackup-x64.exe` ← `-r win-x64` single-file publish of the App
   * `IXAutoBackup-x86.exe` ← `-r win-x86` single-file publish of the App
   * optional zips (single/portable/decryptor) for manual downloads
4. Commit + push, then create the release:

```powershell
gh release create vX.Y.Z <assets...> --title "IX Auto Backup vX.Y.Z" --notes-file notes.md
```

GitHub publishes a `sha256:` digest for every asset; the updater verifies it (plus
size and PE header) before swapping. Portable (folder) installs are not swapped —
they get a link to the releases page instead.

## Licensing (trial + paid plan)

- **Trial:** 30 days from first launch with every feature unlocked (`%APPDATA%\IXAutoBackup\first-run.txt`).
- **Paid key:** after the trial the app locks — tasks/backups are kept, but creating,
  editing and running backups requires activation.
- **Key validity:** 365 days from issue (`issuedUtc + 365`), embedded in the signed payload.
- **Format:** `IXAB1.<base64(payload JSON)>.<base64(RSA-SHA256 signature)>` — verified offline
  against the public key embedded in `LicenseGate.PublicKeyPem`. No server needed.

Issue keys with the vendor tool (run from the repo root):

```powershell
dotnet run --project tools\IXAutoBackup.LicenseTool -- genkey     # once: creates license\private-key.pem
dotnet run --project tools\IXAutoBackup.LicenseTool -- issue "Customer Name" "email@x.com" 365
dotnet run --project tools\IXAutoBackup.LicenseTool -- list        # issued keys + valid/expired status
dotnet run --project tools\IXAutoBackup.LicenseTool -- list --full # ...with complete key strings
dotnet run --project tools\IXAutoBackup.LicenseTool -- verify <key>
```

Every `issue` is appended to `license\issued-keys.csv`
(`issuedUtc,expiresUtc,name,email,days,key`) — your local key registry.
`list` reads it back and marks each row `VALID` / `EXPIRED`.

> ⚠ **`license\private-key.pem` must never be distributed with the application** — anyone
> holding it can mint valid keys. Keep it out of public repos/installers.

## Project layout

```
IXAutoBackup.sln
src\IXAutoBackup.Core\            # engine library (no UI dependencies)
    Engine\BackupEngine.cs        # full/incremental/differential/mirror execution
    Scheduling\ScheduleEvaluator.cs
    State\StateStore.cs           # per-task snapshot persistence (JSON)
    Encryption\EncryptedArchive.cs# AES-256 .ixb container
    Compression\ArchiveReader.cs  # ZIP/.ixb extraction (for restore)
    Compression\ArchiveExtractor.cs # streaming extraction: decrypt-to-temp + extract, progress/cancel/cleanup
    Util\PathUtil.cs
src\IXAutoBackup.App\             # WPF shell + tray + scheduler
    MainWindow.*                  # task list, log pane, toolbar
    TaskEditorWindow.*            # task create/edit dialog
    Services\                     # repository, run service, scheduler, tray log, startup key
    ViewModels\TaskRow.cs
src\IXAutoBackup.Decryptor\       # standalone IX Backup Decryptor (licence-free .ixb opener)
tests\IXAutoBackup.SmokeTest\     # console test harness (engine, scheduler, licensing, extractor)
tests\IXAutoBackup.UiCheck\       # loads every window, drives the task editor
```

## Backup semantics

- **Incremental** copies files whose size/mtime differ from the snapshot of the **previous run**;
  a full run resets the baseline.
- **Differential** copies files that differ from the **last full backup** snapshot.
- Files that fail to copy are left out of the snapshot, so the next run retries them.
- **Mirror** always copies everything and (optionally) deletes destination files that no longer
  exist in the source; reparse points (junctions/symlinks) are skipped to avoid cycles.

## Planned next steps

- Restore browser UI inside the main app (streaming extraction already ships as `ArchiveExtractor`, and the standalone decryptor uses it)
- Windows service mode (run without a logged-in session)
- Email notifications, retention pruning of old run folders
## Licence Key

IXAB1.eyJJZCI6IjUxMDBkY2M1OGE2NzQxYTY5NTVhN2M5NTBlM2FjMTMwIiwiTGljZW5zZWUiOiJJWCBTeXN0ZW1zIiwiRW1haWwiOiJzYWxlc0BpeHN5c3RlbXMuaW4iLCJJc3N1ZWRVdGMiOiIyMDI2LTEyLTE3VDEwOjUwOjI3LjI3NzczM1oiLCJFeHBpcmVzVXRjIjoiMjAyNy0xMi0xN1QxMDo1MDoyNy4yNzc3MzNaIiwiUGxhbiI6IlBybyJ9.fCN2N7ywmobq9S1bDx63csG7WY8eudSRiTSb1G1yzbZQxlCjxYM4rptX2eYyNtI9jO0TGQgplcGXZvCe5kIQZiplg4QMzrqKJIb2YpI3hBBpnSessKL8Ci5knDwOZ4E/bnhONRGlsZ5aGQjuGg6QehiCH9G+NCqlGbmaqEj5N6RhBFFrn2SvxXk9CB0HZE7pP21AE5omtlWBULyvcWZzScRRFcuBUI7uVCQGp8Z90ACipwAaQ4CYIdA7Deahleq8xNO8dA7AFjWP6Fi6dzIUg+k+QEB7uzXyEfDF/PoHth3U1OkCuK/nFdAEqzk1HPHI81NVaY24nSBjXfn3zSlCng==
