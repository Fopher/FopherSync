# FopherSync Project Rules & Guardrails

## 1. RoboCopy Engine & Bitmask Invariants
- **Exit Code Bitmask Analysis (`ExitCodeEvaluator.cs`, called from `RoboCopyRunner.cs`):** Microsoft `robocopy.exe` does not use standard POSIX `0 = success, non-zero = failure` conventions. Exit codes are a bitmask:
  - `0`: No files copied (destination is fully up-to-date).
  - `1`: One or more files copied successfully.
  - `2`: Extra files present in destination.
  - `4`: Mismatched files detected.
  - Exit codes `0` through `7` indicate successful or expected operational states.
  - **Fatal Failure Threshold:** Only exit codes `>= 8` represent fatal execution errors (e.g. access denied, drive disconnected, fatal I/O). **Never** replace the bitmask evaluator with `exitCode != 0` checks.

## 2. Seven Built-In Safety Rails (`PathSafetyValidator.cs`)
- **Validator Guards (enforced by `ValidateJobSafety`, in code order):**
  1. `IdenticalPaths`: source and destination cannot be the exact same path.
  2. `DestinationInsideSource`: destination cannot be a subfolder of source (infinite recursive copying).
  3. `SourceInsideDestination`: source cannot be a subfolder of destination during Mirror/Move operations.
  4. `RootDriveProtection`: drive roots (e.g. `C:\`) are blocked as Mirror/Move destinations.
  5. `ProtectedSystemFolder`: destination inside a protected Windows system directory is blocked.
  6. `SourceNotFound`: source must exist on disk or network (unmounted/disconnected paths abort).
  7. `EmptySourceProtection`: Mirror operations (and any `AbortIfSourceEmpty` job) abort when the source is empty or inaccessible, preventing destination wipes.
- **Policy Rails (enforced outside the validator):**
  - **Safe Incremental by Default:** Default copy flags must strictly use `/E /XO` (never `/MIR` or `/PURGE` unless explicitly chosen and double-confirmed by the user).
  - **Simulation Invariant:** The `-WhatIf` / `/L` simulation flag must always be preserved across runners for dry-run verification.
  - **Double Confirmation:** Require explicit user confirmation before executing any `/MIR` or `/MOVE` operations.

## 3. Security, Encryption & Credential Invariants
- **DPAPI Credential Encryption:** Sensitive credentials (ntfy Bearer tokens, SMTP passwords, webhook secrets) must strictly be encrypted using Windows Data Protection API (`ProtectedData.Protect` with `DataProtectionScope.CurrentUser`) before writing to `AppSettings.json` or SQLite. Never commit or log raw credential strings.
- **Multi-Channel Alerting:** Notification dispatchers (`ntfy`, `Discord`, `SMTP`) must operate asynchronously in parallel without blocking backup completion.

## 4. Task Scheduler & Headless Execution
- **Sleep Catchup:** Windows Task Scheduler task definitions must always specify `StartWhenAvailable = true`.
- **Silent Headless CLI:** Invocations using `--run-job <id> --silent` must execute invisibly without modal dialogs or blocking console prompts.
- **Task XML Encoding Invariant (`TaskSchedulerService.DecodeSchtasksXmlBytes`):** `schtasks /Query /XML` emits UTF-8 bytes despite declaring `encoding="UTF-16"` (verified 2026-12-27). Never decode with a fixed encoding: detect by BOM, then NUL-pattern, then strict UTF-8. A decode failure must fail loudly and never fall through to a blind `/Create /F` (would wipe rich task definitions, e.g. `-RunLevel Highest`). The `/Create /XML` write is UTF-16LE with BOM: `UnicodeEncoding(false, true)` — first ctor arg is endianness, second is BOM.

## 5. Rebuild & Desktop Shortcut
- **Canonical checkout only:** Rebuilds always run in `X:\Fopher\Code\FopherSync` (the canonical checkout on `main`), never in an OpenCode worktree, so `dist` and the desktop shortcut always match the binary that was built.
- **Always use `build.ps1`:** Run `.\build.ps1` from the repo root for any rebuild that should reach the desktop; never bare `dotnet build`. The script enforces the proof gate (build, publish, and the full test suite must pass) before it touches `dist` or refreshes the desktop shortcut, and it stops before touching either if a `FopherSync` process is still running.
- **Never re-point at a failed build:** The desktop shortcut (`FopherSync.lnk` on the Desktop, plus any FopherSync shortcuts in the Start Menu folders) may only be refreshed after the proof gate passes. If a proof-gate stage (build, tests, or the installer-source publish) fails, `dist` and the shortcut keep the previous working build; a failure after `dist` is refreshed only guarantees the shortcut is not re-pointed.
- **Shortcut ownership:** `FixDesktopShortcuts` (`MainWindow.xaml.cs`) and step 4 of `Generate-AppIcon.ps1` only fix the icon and description; neither ever changes the shortcut target. `build.ps1` step 4 is the only place that retargets existing Desktop and Start Menu shortcuts to `dist\FopherSync.exe`; the installer and Setup wizard create their own shortcuts pointing at the installed copy.
- **dist hygiene:** `dist` is gitignored; never commit its contents. Never delete `FopherSync_Setup_v*.exe` (Inno Setup installer) or `psshutdown.exe` from `dist`; the single-file publish and shortcut refresh must preserve them.
- **Verify after rebuild:** Confirm `dist\FopherSync.exe` was produced by the run just completed (fresh timestamp, file version 1.9.0), the Desktop shortcut target/working directory/icon are correct, and the app launches once from the shortcut.
