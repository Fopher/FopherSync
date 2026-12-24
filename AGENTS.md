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
