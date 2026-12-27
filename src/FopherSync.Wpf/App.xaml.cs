using System.Threading;
using System.Windows;
using FopherSync.Core.Engine;
using FopherSync.Core.Models;
using FopherSync.Core.Services;
using FopherSync.Notifications;

namespace FopherSync.Wpf;

public partial class App : Application
{
    /// <summary>
    /// Config-load warnings captured at startup (e.g. a corrupt settings.json was quarantined
    /// before MainWindow's own ConfigService could see the file). MainWindow surfaces them once.
    /// </summary>
    internal static List<string> StartupConfigWarnings = new();

    private async void OnAppStartup(object sender, StartupEventArgs e)
    {
        this.DispatcherUnhandledException += (s, args) =>
        {
            try
            {
                var crashPath = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FopherSync", "crash.log");
                RotateLogIfLarge(crashPath, MaxDiagnosticLogBytes); // L3: bound crash.log growth
                System.IO.File.AppendAllText(crashPath, $"[{DateTime.Now}] {args.Exception}\n\n");
            }
            catch { }
            MessageBox.Show($"FopherSync encountered an unexpected issue:\n{args.Exception.Message}", "FopherSync Error", MessageBoxButton.OK, MessageBoxImage.Error);
            args.Handled = true;
        };

        var configService = new ConfigService();
        var settings = configService.LoadSettings();

        // Capture config-load warnings (e.g. corrupt-file quarantine) for headless logging
        // and for MainWindow's one-time warning dialog (GUI path).
        StartupConfigWarnings = configService.LoadWarnings.ToList();

        // Initialize user's theme mode (Dark, Light, or System)
        ThemeManager.Initialize(settings.ThemeMode);

        // Check if executed silently by Windows Task Scheduler
        if (e.Args.Length >= 1 && (e.Args[0].Equals("--run-all-scheduled", StringComparison.OrdinalIgnoreCase) || e.Args.Contains("--run-all-scheduled", StringComparer.OrdinalIgnoreCase)))
        {
            await RunAllScheduledJobsHeadlessAsync(configService, settings);
            Shutdown();
            return;
        }

        if (e.Args.Length >= 2 && e.Args[0].Equals("--run-job", StringComparison.OrdinalIgnoreCase))
        {
            var jobId = e.Args[1];
            var isSilent = e.Args.Contains("--silent", StringComparer.OrdinalIgnoreCase);

            if (isSilent)
            {
                await RunHeadlessJobAsync(configService, settings, jobId);
                Shutdown();
                return;
            }
        }

        // M7 (finding M5-b): single-instance enforcement for GUI launches. An elevation
        // restart retries acquisition for ~15s so an old instance that is still closing
        // cannot leave the user with a dead app (the pre-M7 one-shot PID wait + immediate
        // self-Shutdown did exactly that). A normal second launch keeps the instant
        // signal-and-exit behavior so bring-to-front stays immediate. Headless invocations
        // already returned above and never reach this block.
        bool isElevationRestart = e.Args.Any(a => a.Equals("--elevation-restart", StringComparison.OrdinalIgnoreCase));
        bool acquired = await StartupHandoff.AcquireWithRetryAsync(
            () =>
            {
                try
                {
                    _singleInstanceMutex = new Mutex(true, MutexName, out bool createdNew);
                    if (createdNew) return true;
                    _singleInstanceMutex.Dispose();
                    _singleInstanceMutex = null;
                    return false;
                }
                catch
                {
                    // Includes AbandonedMutexException (a previous owner died holding the lock):
                    // keep retrying; the give-up path below reports a stuck lock instead of crashing.
                    _singleInstanceMutex = null;
                    return false;
                }
            },
            attempts: isElevationRestart ? StartupHandoff.RestartRetryAttempts : 1,
            delayMs: StartupHandoff.RestartRetryDelayMs);

        if (!acquired)
        {
            // Another instance holds the lock. Signal it to restore its window (best effort).
            try
            {
                if (EventWaitHandle.TryOpenExisting(EventName, out var signalEvent))
                {
                    signalEvent.Set();
                    signalEvent.Dispose();
                }
            }
            catch { }

            if (isElevationRestart)
            {
                // Wording is flow-neutral on purpose: this dialog also serves the job-save
                // and settings-save elevation flows, where those changes are persisted
                // BEFORE the restart is offered - only the task sync goes unapplied
                // (@reviewer M7 finding 1). "The action you asked for did not complete"
                // is accurate for all three flows and matches the decline copy.
                MessageBox.Show("FopherSync could not restart as Administrator: the previous window did not close and release its lock in time.\n\nThe action you asked for did not complete. FopherSync may still be open in its original window; if it is still open, close it and try again.",
                    "Restart Did Not Complete", MessageBoxButton.OK, MessageBoxImage.Warning);
            }

            Shutdown();
            return;
        }

        // Setup background listener for wake-up signals from secondary launches
        try
        {
            _bringToFrontEvent = new EventWaitHandle(false, EventResetMode.AutoReset, EventName);
            var listenerThread = new Thread(() =>
            {
                while (_bringToFrontEvent != null)
                {
                    try
                    {
                        if (_bringToFrontEvent.WaitOne())
                        {
                            Current?.Dispatcher.Invoke(() =>
                            {
                                if (Current.MainWindow is MainWindow win)
                                {
                                    win.Show();
                                    if (win.WindowState == WindowState.Minimized)
                                        win.WindowState = WindowState.Normal;
                                    win.Activate();
                                    win.Focus();
                                }
                            });
                        }
                    }
                    catch (ObjectDisposedException)
                    {
                        break;
                    }
                    catch { }
                }
            })
            {
                IsBackground = true,
                Name = "SingleInstanceListener"
            };
            listenerThread.Start();
        }
        catch { }

        // Standard GUI launch
        var mainWindow = new MainWindow();
        mainWindow.Show();

        if (settings.StartMinimizedToTray)
        {
            mainWindow.WindowState = WindowState.Minimized;
            mainWindow.Hide();
        }
    }

    private static Mutex? _singleInstanceMutex;
    private static EventWaitHandle? _bringToFrontEvent;
    private const string MutexName = "Local\\FopherSync_SingleInstance_Mutex";
    private const string EventName = "Local\\FopherSync_BringToFront_Event";

    public static bool TryRestartAsAdministrator(out string? error, out bool userCancelled)
    {
        error = null;
        userCancelled = false;
        try
        {
            var exePath = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(exePath))
            {
                error = "Could not determine FopherSync executable path.";
                return false;
            }

            var psi = new System.Diagnostics.ProcessStartInfo
            {
                FileName = exePath,
                // M7 (finding M5-b): marker for the retry handoff. The elevated instance
                // retries single-instance acquisition (~15s) instead of the old one-shot
                // PID wait + immediate self-Shutdown that could leave the app dead.
                Arguments = "--elevation-restart",
                UseShellExecute = true,
                Verb = "runas"
            };

            System.Diagnostics.Process.Start(psi);
            return true;
        }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            // M7 (finding M5-c): a UAC decline must not be a silent no-op. The caller
            // (RestartAsAdminAndExit) surfaces this in its dialog with cancel-specific
            // framing. The message stays flow-neutral: this method also serves the
            // job-save and settings-save elevation flows, where "the backup did not run"
            // would be misleading (@skeptic review, M7).
            userCancelled = true;
            error = "You cancelled the Administrator prompt, so this action did not complete. Try again and approve the prompt to run with the required permissions.";
            return false;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try { _bringToFrontEvent?.Dispose(); } catch { }
        _bringToFrontEvent = null;

        if (_singleInstanceMutex != null)
        {
            try { _singleInstanceMutex.ReleaseMutex(); } catch { }
            try { _singleInstanceMutex.Dispose(); } catch { }
            _singleInstanceMutex = null;
        }

        base.OnExit(e);
    }

    private static async Task RunHeadlessJobAsync(ConfigService configService, AppSettings settings, string jobId)
    {
        var jobs = configService.LoadJobs();

        // Surface any config-load warnings (e.g. corrupt-file quarantine) in the run log.
        foreach (var warning in configService.LoadWarnings)
            AppendScheduledRunLog($"[CONFIG WARNING] {warning}");

        var job = jobs.FirstOrDefault(j => j.Id.Equals(jobId, StringComparison.OrdinalIgnoreCase));
        if (job == null) return;

        var runner = new RoboCopyRunner();
        var logDir = string.IsNullOrEmpty(settings.LogDirectory) ? configService.DefaultLogDirectory : settings.LogDirectory;

        // Run RoboCopy job
        var record = await runner.RunJobAsync(job, logDir, false, default, settings.DefaultArchiveRetentionCount);

        // H5: another run of this job is already in progress; skip without touching
        // job metadata, history, or notifications.
        if (record.WasSkipped)
        {
            // M9/(6): '[SKIP] '<name>' matches the multi-job path and the [NOTIFY] style.
            AppendScheduledRunLog($"[SKIP] '{job.Name}': {record.ExitSummary}");
            return;
        }

        // Update Job metadata
        job.LastRunAt = record.EndTime;
        job.LastRunStatus = record.Status;
        job.LastRunMessage = record.ExitSummary;
        configService.SaveJobs(jobs);

        // Record in SQLite history database
        var db = new JobHistoryDatabase(configService.DatabaseFilePath);
        await db.InsertRunRecordAsync(record);

        // Dispatch notifications (ntfy.sh, Discord, Gmail/SMTP)
        var dispatcher = new NotificationDispatcher(settings.Notifications);
        var notifyResults = await dispatcher.DispatchAsync(record);
        // M6: surface notification failures in the scheduled-run log (previously 100% silent).
        // M9/(27): a successful SMTP send that went out WITHOUT TLS (allow-insecure opt-in)
        // carries the InsecureSendMarker; log an audit line so the state leaves a trace.
        foreach (var r in notifyResults)
        {
            if (!r.Success)
                AppendScheduledRunLog($"[NOTIFY] '{job.Name}': {r.Channel} failed - {r.Message}");
            else if (r.Message.Contains(SmtpNotifier.InsecureSendMarker, StringComparison.Ordinal))
                AppendScheduledRunLog($"[NOTIFY] '{job.Name}': {r.Channel} sent without TLS (insecure opt-in).");
        }

        // Residual (26): headless runs must stay invisible (AGENTS.md Section 4) - the 60s
        // countdown dialog is replaced by a direct sleep request, logged for auditability.
        if (PowerService.ShouldRequestHeadlessSleep(settings))
        {
            AppendScheduledRunLog("[POWER] Sleep-after-complete: scheduled runs skip the countdown dialog. Requesting sleep now.");
            // M7 (@skeptic F2): log the outcome too - with forceCritical:false a held
            // sleep blocker makes Sleep() return false, which would otherwise be silent.
            bool slept = PowerService.Sleep();
            AppendScheduledRunLog(slept
                ? "[POWER] Sleep request succeeded; the system has resumed."
                : "[POWER] Sleep request was declined by an active sleep blocker; the system stayed awake.");
        }
        else if (settings.SleepAfterComplete)
        {
            // Phrasing aligned with the all-scheduled headless path (@ux audit, M7 finding 3).
            AppendScheduledRunLog($"[POWER] Sleep-after-complete is enabled, but suppressed because current time is within quiet hours ({PowerService.FormatPreventSleepWindow(settings)}). System will remain awake.");
        }
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct ProcessBasicInformation
    {
        public IntPtr ExitStatus;
        public IntPtr PebBaseAddress;
        public IntPtr AffinityMask;
        public IntPtr BasePriority;
        public IntPtr UniqueProcessId;
        public IntPtr InheritedFromUniqueProcessId;
    }

    [System.Runtime.InteropServices.DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(
        IntPtr processHandle, int processInformationClass,
        ref ProcessBasicInformation processInformation, int processInformationLength, out int returnLength);

    /// <summary>L3: diagnostic logs (crash.log, scheduled_run.log) rotate once they reach this size.</summary>
    private const long MaxDiagnosticLogBytes = 1024 * 1024; // 1 MB

    /// <summary>
    /// L3: rotates a log file once it reaches maxBytes by renaming it to "&lt;name&gt;.1"
    /// (overwriting any previous rotation). Best effort: rotation failures must never
    /// break logging or the run. Called before each append so the crash log and the
    /// headless scheduled-run log cannot grow without bound.
    /// M9/(19) accepted residual: while a previous ".1" rotation is held open by
    /// another process, both the delete and the move fail, so the log keeps growing
    /// until that lock is released. Documented as acceptable best-effort behavior.
    /// </summary>
    private static void RotateLogIfLarge(string path, long maxBytes)
    {
        try
        {
            var fi = new System.IO.FileInfo(path);
            if (!fi.Exists || fi.Length < maxBytes) return;
            var rotated = path + ".1";
            try { System.IO.File.Delete(rotated); } catch { /* best effort */ }
            fi.MoveTo(rotated);
        }
        catch { /* best effort */ }
    }

    /// <summary>
    /// Appends a timestamped line to the headless scheduled-run log. Best effort:
    /// logging failures must never affect the run itself.
    /// </summary>
    private static void AppendScheduledRunLog(string message)
    {
        try
        {
            var logPath = System.IO.Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "FopherSync", "scheduled_run.log");
            RotateLogIfLarge(logPath, MaxDiagnosticLogBytes); // L3: bound scheduled_run.log growth
            System.IO.File.AppendAllText(logPath, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {message}\n");
        }
        catch { }
    }

    /// <summary>
    /// Writes diagnostics describing how/why this scheduled run was launched
    /// (command line, parent process, session, uptime) to help trace unexpected runs.
    /// </summary>
    private static void LogLaunchContext(Action<string> log)
    {
        try
        {
            using var self = System.Diagnostics.Process.GetCurrentProcess();
            log($"[LAUNCH] Command line: {Environment.CommandLine}");
            log($"[LAUNCH] Exe: {Environment.ProcessPath}");
            log($"[LAUNCH] PID {self.Id}, session {self.SessionId}, user {Environment.UserDomainName}\\{Environment.UserName}, interactive={Environment.UserInteractive}");
            log($"[LAUNCH] Process start (local): {self.StartTime:yyyy-MM-dd HH:mm:ss}; system uptime: {TimeSpan.FromMilliseconds(Environment.TickCount64):d\\.hh\\:mm\\:ss}");

            var pbi = new ProcessBasicInformation();
            if (NtQueryInformationProcess(self.Handle, 0, ref pbi, System.Runtime.InteropServices.Marshal.SizeOf<ProcessBasicInformation>(), out _) == 0)
            {
                var parentId = pbi.InheritedFromUniqueProcessId.ToInt32();
                try
                {
                    using var parent = System.Diagnostics.Process.GetProcessById(parentId);
                    string parentPath;
                    try { parentPath = parent.MainModule?.FileName ?? "(unknown path)"; }
                    catch { parentPath = "(path inaccessible)"; }
                    log($"[LAUNCH] Parent process: {parent.ProcessName} (PID {parentId}) {parentPath}");
                }
                catch
                {
                    log($"[LAUNCH] Parent process PID {parentId} (no longer running)");
                }
            }
        }
        catch (Exception ex)
        {
            log($"[LAUNCH] Could not gather launch context: {ex.Message}");
        }
    }

    private static async Task RunAllScheduledJobsHeadlessAsync(ConfigService configService, AppSettings settings)
    {
        var crashLogPath = System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "FopherSync", "scheduled_run.log");

        void Log(string msg)
        {
            try
            {
                RotateLogIfLarge(crashLogPath, MaxDiagnosticLogBytes); // L3: bound scheduled_run.log growth
                System.IO.File.AppendAllText(crashLogPath, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {msg}\n");
            }
            catch { }
        }

        Log("=== Scheduled run started ===");
        LogLaunchContext(Log);

        var allJobs = configService.LoadJobs();
        Log($"Total jobs loaded: {allJobs.Count}");

        // Surface any config-load warnings (e.g. corrupt-file quarantine) in the run log.
        foreach (var warning in configService.LoadWarnings)
            Log($"[CONFIG WARNING] {warning}");

        // Prefer jobs explicitly marked for the schedule; fall back to ALL jobs
        var jobsToRun = allJobs.Where(j => j.IsScheduled).ToList();
        if (jobsToRun.Count == 0)
        {
            Log("No jobs explicitly marked IsScheduled; falling back to ALL jobs.");
            jobsToRun = allJobs;
        }

        if (jobsToRun.Count == 0)
        {
            Log("No jobs exist at all. Exiting.");
            return;
        }

        Log($"Running {jobsToRun.Count} job(s): {string.Join(", ", jobsToRun.Select(j => j.Name))}");

        // If Wake-on-LAN is enabled, wake the destination server and await its readiness
        if (settings.RemoteServer.WakeOnLanEnabled && !string.IsNullOrWhiteSpace(settings.RemoteServer.ServerMacAddress))
        {
            Log($"[WoL] Waking destination server '{settings.RemoteServer.ServerHostName}' ({settings.RemoteServer.ServerMacAddress})...");
            await WakeOnLanService.WakeAndAwaitAsync(
                settings.RemoteServer.ServerMacAddress,
                settings.RemoteServer.ServerHostName,
                settings.RemoteServer.WakeWaitSeconds,
                msg => Log(msg));
        }

        var runner = new RoboCopyRunner();
        var logDir = string.IsNullOrEmpty(settings.LogDirectory) ? configService.DefaultLogDirectory : settings.LogDirectory;
        var db = new JobHistoryDatabase(configService.DatabaseFilePath);
        var dispatcher = new NotificationDispatcher(settings.Notifications);

        long totalCopied = 0;
        long totalErrors = 0;
        int skippedCount = 0; // M9/(8): distinguishes "all skipped" from "all up to date"

        foreach (var job in jobsToRun)
        {
            Log($"Starting job: '{job.Name}' ({job.Id})");
            var record = await runner.RunJobAsync(job, logDir, false, default, settings.DefaultArchiveRetentionCount);

            // H5: another run of this job is already in progress; skip this job without
            // touching totals, metadata, history, or notifications, and continue the loop.
            if (record.WasSkipped)
            {
                skippedCount++;
                Log($"[SKIP] '{job.Name}': {record.ExitSummary}");
                continue;
            }

            totalCopied += record.FilesCopied;
            totalErrors += record.ErrorCount;

            job.LastRunAt = record.EndTime;
            job.LastRunStatus = record.Status;
            job.LastRunMessage = record.ExitSummary;

            await db.InsertRunRecordAsync(record);
            var notifyResults = await dispatcher.DispatchAsync(record);
            // M6: surface notification failures in the scheduled-run log (previously 100% silent).
            // M9/(27): successful-but-insecure SMTP sends carry the InsecureSendMarker;
            // log an audit line (same treatment as the single-job headless path).
            foreach (var r in notifyResults)
            {
                if (!r.Success)
                    Log($"[NOTIFY] '{job.Name}': {r.Channel} failed - {r.Message}");
                else if (r.Message.Contains(SmtpNotifier.InsecureSendMarker, StringComparison.Ordinal))
                    Log($"[NOTIFY] '{job.Name}': {r.Channel} sent without TLS (insecure opt-in).");
            }

            Log($"Finished job: '{job.Name}' -> {record.Status} ({record.DurationSeconds:F1}s, {record.FilesCopied} copied)");
        }

        // Save updated jobs list with run timestamps
        configService.SaveJobs(allJobs);
        Log("All jobs complete. Saved metadata.");

        // If remote server sleep is enabled, send sleep signal to destination server
        if (settings.RemoteServer.SleepServerAfterComplete && !string.IsNullOrWhiteSpace(settings.RemoteServer.ServerHostName))
        {
            Log($"[REMOTE SLEEP] Signaling server '{settings.RemoteServer.ServerHostName}' to sleep...");
            await WakeOnLanService.ExecuteRemoteSleepAsync(
                settings.RemoteServer.ServerHostName,
                settings.RemoteServer.RemoteSleepCommand,
                settings.RemoteServer.ServerUsername,
                settings.RemoteServer.ServerPassword,
                msg => Log(msg));
        }

        // Residual (26): headless runs must stay invisible (AGENTS.md Section 4) - the 60s
        // countdown dialog is replaced by a direct sleep request, logged for auditability.
        if (PowerService.ShouldRequestHeadlessSleep(settings))
        {
            // M9/(8): when every job was skipped (lock held by another run), the
            // "already up to date" claim would be false; say what happened instead.
            var summaryMsg = totalCopied > 0
                ? $"All scheduled backups completed successfully ({totalCopied:N0} files copied)."
                : skippedCount == jobsToRun.Count
                    ? "All scheduled jobs were skipped because another run of each job is already in progress. No action is needed."
                    : "All scheduled backups completed. Files are already fully up to date (0 new files needed copying).";
            Log($"[POWER] Sleep-after-complete: scheduled runs skip the countdown dialog. {summaryMsg} Requesting sleep now.");
            // M7 (@skeptic F2): log the outcome too - see the single-job headless path.
            bool slept = PowerService.Sleep();
            Log(slept
                ? "[POWER] Sleep request succeeded; the system has resumed."
                : "[POWER] Sleep request was declined by an active sleep blocker; the system stayed awake.");
        }
        else if (settings.SleepAfterComplete)
        {
            Log($"[POWER] Sleep-after-complete is enabled, but suppressed because current time is within quiet hours ({PowerService.FormatPreventSleepWindow(settings)}). System will remain awake.");
        }

        Log("=== Scheduled run finished ===");
    }
}
