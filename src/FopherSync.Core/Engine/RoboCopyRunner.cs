using System.Diagnostics;
using System.Text;
using FopherSync.Core.Models;
using FopherSync.Core.Safety;
using FopherSync.Core.Security;

namespace FopherSync.Core.Engine;

public class RoboCopyRunner
{
    public event Action<string>? OnOutputLine;

    public async Task<JobRunRecord> RunJobAsync(
        BackupJob job,
        string logDirectory,
        bool isDryRun = false,
        CancellationToken cancellationToken = default,
        int defaultRetention = 5)
    {
        // H5: per-job run lock (named mutex + sidecar). A second concurrent caller
        // (e.g. a manual GUI run while the scheduled run is active, or a duplicated
        // task) skips with a log instead of fighting over the same source/destination.
        var runLock = JobRunLock.TryAcquire(job.Id);
        if (runLock == null)
        {
            var skipped = BuildSkippedRecord(job, isDryRun);
            OnOutputLine?.Invoke($"[SKIP] {skipped.ExitSummary}");
            return skipped;
        }

        try
        {
            return await RunJobInternalAsync(job, logDirectory, isDryRun, cancellationToken, defaultRetention);
        }
        finally
        {
            runLock.Dispose();
        }
    }

    private static JobRunRecord BuildSkippedRecord(BackupJob job, bool isDryRun)
    {
        var now = DateTime.UtcNow;
        return new JobRunRecord
        {
            JobId = job.Id,
            JobName = job.Name,
            StartTime = now,
            EndTime = now,
            DurationSeconds = 0,
            WasDryRun = isDryRun,
            WasSkipped = true,
            Status = JobStatus.Idle,
            ExitSummary = "Another run of this job is already in progress. Two backups of the same source and destination would fight over files, so this run was skipped."
        };
    }

    private async Task<JobRunRecord> RunJobInternalAsync(
        BackupJob job,
        string logDirectory,
        bool isDryRun,
        CancellationToken cancellationToken,
        int defaultRetention)
    {
        var record = new JobRunRecord
        {
            JobId = job.Id,
            JobName = job.Name,
            StartTime = DateTime.UtcNow,
            WasDryRun = isDryRun
        };

        // Ensure log directory exists
        Directory.CreateDirectory(logDirectory);
        var safeJobName = string.Join("_", job.Name.Split(Path.GetInvalidFileNameChars()));
        var logFileName = $"{DateTime.UtcNow:yyyyMMdd_HHmmss}_{safeJobName}.log";
        var logFilePath = Path.Combine(logDirectory, logFileName);
        record.LogFilePath = logFilePath;

        // 1. Mandatory Safety Pre-flight validation
        try
        {
            PathSafetyValidator.ValidateJobSafety(job, isDryRun);
        }
        catch (SafetyGuardException ex)
        {
            record.EndTime = DateTime.UtcNow;
            record.DurationSeconds = (record.EndTime - record.StartTime).TotalSeconds;
            record.Status = JobStatus.AbortedBySafetyGuard;
            record.ExitSummary = $"Safety Rail Blocked Execution: [{ex.RuleName}] {ex.Message}";
            record.ErrorDetails = ex.Message;
            OnOutputLine?.Invoke($"[SAFETY RAIL VIOLATION] {ex.Message}");
            return record;
        }

        // 1b. Elevation check for Backup Mode & NTFS Permissions (/B requires SeBackupPrivilege even with /L)
        if (job.PreserveSecurityPermissions && !ElevationHelper.IsElevated())
        {
            record.EndTime = DateTime.UtcNow;
            record.DurationSeconds = (record.EndTime - record.StartTime).TotalSeconds;
            record.Status = JobStatus.Failed;
            record.ExitSummary = "Administrator privileges required for Backup Mode & NTFS Permissions.";
            record.ErrorDetails = "This job has 'Backup Mode & Preserve NTFS Permissions' enabled (/B /COPY:DATS /SECFIX), which requires running FopherSync as Administrator (or registering the scheduled task with highest privileges).";
            OnOutputLine?.Invoke($"[ELEVATION REQUIRED] {record.ErrorDetails}");
            return record;
        }

        // 2. Pre-backup script hook
        // M9/(15): dry-run mode never executes real scripts (a preview must not run
        // user code); a configured script is acknowledged with a skip line instead.
        if (!isDryRun && !string.IsNullOrWhiteSpace(job.PreBackupScript))
        {
            OnOutputLine?.Invoke($"[PRE-SCRIPT] Executing pre-backup script: {job.PreBackupScript}");
            // M2: a pre-script that fails, times out, or is cancelled aborts the job (the
            // backup has not run yet). Each outcome gets a truthful message.
            var preOutcome = await ExecuteScriptAsync(job.PreBackupScript, job.ScriptTimeoutSeconds, cancellationToken);
            if (preOutcome != ScriptOutcome.Success)
            {
                record.EndTime = DateTime.UtcNow;
                record.DurationSeconds = (record.EndTime - record.StartTime).TotalSeconds;
                record.Status = JobStatus.Failed;
                switch (preOutcome)
                {
                    case ScriptOutcome.TimedOut:
                        record.ExitSummary = $"Pre-backup script timed out after {job.ScriptTimeoutSeconds}s and was terminated.";
                        record.ErrorDetails = $"The pre-backup script exceeded its {job.ScriptTimeoutSeconds}s timeout. Increase the job's script timeout or fix the script.";
                        break;
                    case ScriptOutcome.Cancelled:
                        record.ExitSummary = "Pre-backup script was cancelled.";
                        break;
                    default:
                        record.ExitSummary = "Pre-backup script failed.";
                        // M9/(14): Failed also covers launch failures, so the wording must
                        // not claim the script definitely ran and exited non-zero.
                        record.ErrorDetails = "The pre-backup script could not be started or returned a non-zero exit code.";
                        break;
                }
                OnOutputLine?.Invoke($"[PRE-SCRIPT] {record.ExitSummary}");
                return record;
            }
        }
        else if (isDryRun && !string.IsNullOrWhiteSpace(job.PreBackupScript))
        {
            OnOutputLine?.Invoke("[PRE-SCRIPT] Skipped: dry-run mode does not execute scripts.");
        }

        // 2b. Iterative backups: preserve the previous backup before the main sync touches it
        if (job.KeepIterations && !isDryRun)
        {
            bool archived;
            try
            {
                archived = await BackupArchiver.ArchiveAsync(job, line => OnOutputLine?.Invoke(line), cancellationToken);
            }
            catch (OperationCanceledException)
            {
                record.EndTime = DateTime.UtcNow;
                record.DurationSeconds = (record.EndTime - record.StartTime).TotalSeconds;
                record.Status = JobStatus.Failed;
                record.ExitSummary = "Operation was cancelled by user.";
                OnOutputLine?.Invoke("[CANCELLED] Backup run cancelled.");
                return record;
            }

            if (!archived)
            {
                record.EndTime = DateTime.UtcNow;
                record.DurationSeconds = (record.EndTime - record.StartTime).TotalSeconds;
                record.Status = JobStatus.Failed;
                record.ExitSummary = "Could not archive the previous backup; run aborted to keep the main backup untouched.";
                record.ErrorDetails = "Iterative backup archive step failed (see log output).";
                OnOutputLine?.Invoke("[ARCHIVE] Aborting run: previous backup could not be preserved.");
                return record;
            }
        }

        // 3. Build RoboCopy arguments
        var args = RoboCopyArgsBuilder.BuildArguments(job, logFilePath, isDryRun);
        OnOutputLine?.Invoke($"[START] robocopy.exe {args}");

        var logBuffer = new StringBuilder();
        var startInfo = new ProcessStartInfo
        {
            FileName = "robocopy.exe",
            Arguments = args,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        using var process = new Process { StartInfo = startInfo };

        // M5 gate (M-3): both handlers run on threadpool threads and can fire concurrently,
        // and the L3 trim's Remove() is a new mutator on the thread-unsafe StringBuilder.
        // Every buffer mutation happens under one lock; OnOutputLine fires OUTSIDE the lock
        // (a subscriber may marshal to the UI thread, and holding the lock across that could
        // deadlock against the read below).
        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data != null)
            {
                lock (logBuffer)
                {
                    logBuffer.AppendLine(e.Data);
                    TrimLogBuffer(logBuffer);
                }
                OnOutputLine?.Invoke(e.Data);
            }
        };

        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data != null)
            {
                lock (logBuffer)
                {
                    logBuffer.AppendLine($"[STDERR] {e.Data}");
                    TrimLogBuffer(logBuffer);
                }
                OnOutputLine?.Invoke($"[STDERR] {e.Data}");
            }
        };

        try
        {
            process.Start();
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            await process.WaitForExitAsync(cancellationToken);
            process.WaitForExit(); // synchronous drain: guarantees the output handlers have completed before the buffer is read

            record.EndTime = DateTime.UtcNow;
            record.DurationSeconds = (record.EndTime - record.StartTime).TotalSeconds;
            record.ExitCode = process.ExitCode;

            var (status, summary) = ExitCodeEvaluator.Evaluate(process.ExitCode);
            record.Status = status;
            record.ExitSummary = summary;

            // Parse detailed statistics from the captured log output
            string fullLog;
            lock (logBuffer) { fullLog = logBuffer.ToString(); }
            var stats = LogParser.ParseSummary(fullLog);
            record.FilesCopied = stats.CopiedFiles;
            record.FilesTotal = stats.TotalFiles;
            record.BytesTransferred = stats.CopiedBytes;
            record.ErrorCount = stats.FailedFiles + stats.FailedDirs;

            OnOutputLine?.Invoke($"[FINISHED] Exit Code: {record.ExitCode} -> {summary}");
        }
        catch (OperationCanceledException)
        {
            try { if (!process.HasExited) process.Kill(true); } catch { /* ignore */ }
            record.EndTime = DateTime.UtcNow;
            record.DurationSeconds = (record.EndTime - record.StartTime).TotalSeconds;
            record.Status = JobStatus.Failed;
            record.ExitSummary = "Operation was cancelled by user.";
            OnOutputLine?.Invoke("[CANCELLED] Backup run cancelled.");
            return record;
        }
        catch (Exception ex)
        {
            record.EndTime = DateTime.UtcNow;
            record.DurationSeconds = (record.EndTime - record.StartTime).TotalSeconds;
            record.Status = JobStatus.Failed;
            record.ExitSummary = $"Process error: {ex.Message}";
            record.ErrorDetails = ex.ToString();
            OnOutputLine?.Invoke($"[ERROR] {ex.Message}");
            return record;
        }

        // 3b. Iterative backups: remove the oldest archives beyond the retention count
        if (job.KeepIterations && !isDryRun && record.Status != JobStatus.Failed)
        {
            BackupArchiver.Prune(job, BackupArchiver.ResolveRetention(job, defaultRetention), line => OnOutputLine?.Invoke(line));
        }

        // 4. Post-backup script hook
        // M9/(15): dry-run mode never executes real scripts (see the pre-script gate).
        if (!isDryRun && !string.IsNullOrWhiteSpace(job.PostBackupScript) && record.Status != JobStatus.Failed)
        {
            OnOutputLine?.Invoke($"[POST-SCRIPT] Executing post-backup script: {job.PostBackupScript}");
            // M2: the backup copy has already succeeded, so a post-script problem is a
            // WARNING, never a job failure. Log it truthfully (fail / timeout / cancel) and
            // append to the summary so it persists in run history.
            var postOutcome = await ExecuteScriptAsync(job.PostBackupScript, job.ScriptTimeoutSeconds, cancellationToken);
            if (postOutcome != ScriptOutcome.Success)
            {
                var detail = postOutcome switch
                {
                    ScriptOutcome.TimedOut => $"timed out after {job.ScriptTimeoutSeconds}s and was terminated",
                    ScriptOutcome.Cancelled => "was cancelled",
                    // M9/(14): Failed also covers launch failures; do not claim the
                    // script definitely ran and exited non-zero.
                    _ => "failed or could not be started"
                };
                // M9/(23): ' | ' instead of a raw newline - ExitSummary is bound to a
                // NoWrap+TextTrimming grid cell and flows into jobs.json; a single-line
                // separator keeps both renderings predictable.
                record.ExitSummary += $" | Post-backup script {detail}.";
                OnOutputLine?.Invoke($"[POST-SCRIPT] WARNING: post-backup script {detail}.");
            }
        }
        else if (isDryRun && !string.IsNullOrWhiteSpace(job.PostBackupScript) && record.Status != JobStatus.Failed)
        {
            OnOutputLine?.Invoke("[POST-SCRIPT] Skipped: dry-run mode does not execute scripts.");
        }

        return record;
    }

    /// <summary>L3: cap for the in-memory robocopy log buffer (10 MB of characters).</summary>
    internal const int MaxLogBufferChars = 10 * 1024 * 1024; // 10 MB

    /// <summary>
    /// L3: caps the in-memory log buffer. Verbose /V output on a huge backup can grow
    /// this without bound during a run. LogParser only needs the trailing summary rows
    /// (robocopy's own /TEE /LOG+ persists the full output to logFilePath independently),
    /// so once over the cap we drop the oldest lines and keep the tail. Trim to half the
    /// cap so we do not re-scan on every subsequent append. Extracted from the former
    /// local function (logic unchanged) so it can be unit-tested.
    /// </summary>
    internal static void TrimLogBuffer(StringBuilder logBuffer)
    {
        if (logBuffer.Length <= MaxLogBufferChars) return;
        var keepFrom = logBuffer.Length - (MaxLogBufferChars / 2);
        var slice = logBuffer.ToString(keepFrom, logBuffer.Length - keepFrom);
        // M9/(24): bound the boundary search to the first CAP/4 chars of the slice.
        // Without the bound, one uninterrupted line spanning most of the CAP/2 window
        // puts the first newline near the buffer's end and leaves almost nothing
        // behind. Bounded, at least CAP/4 always survives (robocopy lines are bounded
        // by MAX_PATH ~32KB, so this is defense in depth; the full log is persisted
        // to disk via /LOG+ regardless).
        var searchLen = Math.Min(MaxLogBufferChars / 4, slice.Length);
        var newline = slice.IndexOf('\n', 0, searchLen);
        var dropChars = newline >= 0 ? keepFrom + newline + 1 : keepFrom;
        logBuffer.Remove(0, dropChars);
    }

    internal static async Task<ScriptOutcome> ExecuteScriptAsync(
        string scriptPath,
        int timeoutSeconds,
        CancellationToken cancellationToken)
    {
        var isPowerShell = scriptPath.EndsWith(".ps1", StringComparison.OrdinalIgnoreCase);
        var psi = new ProcessStartInfo
        {
            FileName = isPowerShell ? "powershell.exe" : "cmd.exe",
            Arguments = isPowerShell ? $"-NoProfile -ExecutionPolicy Bypass -File \"{scriptPath}\"" : $"/c \"{scriptPath}\"",
            CreateNoWindow = true,
            UseShellExecute = false
        };

        Process? proc = null;
        try
        {
            // M9/(20): fail fast on an already-cancelled caller token instead of
            // launching a process only to kill it immediately. The throw lands in the
            // cancellation handler below (proc is still null, nothing to kill).
            cancellationToken.ThrowIfCancellationRequested();
            proc = Process.Start(psi);
            if (proc == null) return ScriptOutcome.Failed;

            // M2: arm a per-script timeout linked with the caller's cancellation token so a
            // hung script cannot block the job forever, while still distinguishing a user
            // cancel from a timeout. timeoutSeconds <= 0 disables the timeout.
            using var timeoutCts = new CancellationTokenSource();
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);
            if (timeoutSeconds > 0)
                timeoutCts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));

            await proc.WaitForExitAsync(linked.Token);
            return proc.ExitCode == 0 ? ScriptOutcome.Success : ScriptOutcome.Failed;
        }
        catch (OperationCanceledException)
        {
            // Either the user cancelled or the script timed out. Kill the whole tree either
            // way (scripts spawn children via cmd.exe / powershell.exe) so nothing outlives
            // the job, then report which it was.
            var userCancelled = cancellationToken.IsCancellationRequested;
            // M9/(16) accepted residual: the HasExited guard skips the tree-kill once the
            // script's main process already exited; any grandchildren then have no tree
            // left to enumerate from proc. The window is microseconds and the job's own
            // logging is unaffected, so this is documented rather than restructured.
            try { if (proc != null && !proc.HasExited) proc.Kill(entireProcessTree: true); } catch { /* best effort */ }
            return userCancelled ? ScriptOutcome.Cancelled : ScriptOutcome.TimedOut;
        }
        catch
        {
            // Same HasExited guard window as above (M9/(16) accepted residual).
            try { if (proc != null && !proc.HasExited) proc.Kill(entireProcessTree: true); } catch { /* best effort */ }
            return ScriptOutcome.Failed;
        }
        finally
        {
            proc?.Dispose();
        }
    }

    internal enum ScriptOutcome { Success, Failed, TimedOut, Cancelled }
}
