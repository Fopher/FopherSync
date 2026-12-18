# FopherSync Project Rules & Guardrails

## 1. RoboCopy Engine & Bitmask Invariants
- **Exit Code Bitmask Analysis (`RoboCopyRunner.cs`):** Microsoft `robocopy.exe` does not use standard POSIX `0 = success, non-zero = failure` conventions. Exit codes are a bitmask:
  - `0`: No files copied (destination is fully up-to-date).
  - `1`: One or more files copied successfully.
  - `2`: Extra files present in destination.
  - `4`: Mismatched files detected.
  - Exit codes `0` through `7` indicate successful or expected operational states.
  - **Fatal Failure Threshold:** Only exit codes `>= 8` represent fatal execution errors (e.g. access denied, drive disconnected, fatal I/O). **Never** replace the bitmask evaluator with `exitCode != 0` checks.

## 2. Seven Built-In Safety Rails (`PathSafetyValidator.cs`)
- **Safe Incremental by Default:** Default copy flags must strictly use `/E /XO` (never `/MIR` or `/PURGE` unless explicitly chosen and double-confirmed by the user).
- **Empty Source Protection:** Abort immediately before initiating any mirror operation if the source directory is empty or unmounted.
- **Root & Collision Protection:** Block execution if source equals destination, or if destination targets a drive root (e.g. `C:\`).
- **Simulation Invariant:** The `-WhatIf` / `/L` simulation flag must always be preserved across runners for dry-run verification.
- **Double Confirmation:** Require explicit user confirmation before executing any `/MIR` or `/MOVE` operations.

## 3. Security, Encryption & Credential Invariants
- **DPAPI Credential Encryption:** Sensitive credentials (ntfy Bearer tokens, SMTP passwords, webhook secrets) must strictly be encrypted using Windows Data Protection API (`ProtectedData.Protect` with `DataProtectionScope.CurrentUser`) before writing to `AppSettings.json` or SQLite. Never commit or log raw credential strings.
- **Multi-Channel Alerting:** Notification dispatchers (`ntfy`, `Discord`, `SMTP`) must operate asynchronously in parallel without blocking backup completion.

## 4. Task Scheduler & Headless Execution
- **Sleep Catchup:** Windows Task Scheduler task definitions must always specify `StartWhenAvailable = true`.
- **Silent Headless CLI:** Invocations using `--run-job <id> --silent` must execute invisibly without modal dialogs or blocking console prompts.
