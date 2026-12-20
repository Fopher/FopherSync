using System.Text.Json;

namespace FopherSync.Core.Engine;

/// <summary>
/// H5 per-job run guard: a named mutex (the sole arbiter, reachable across elevation
/// levels for the same user in one session) plus a lock-file sidecar under
/// %LOCALAPPDATA%\FopherSync\locks (probeable by installers/uninstallers for M7).
///
/// Acquisition rules:
/// - The named mutex is the ONLY arbiter and is taken non-blocking: a second caller never
///   waits, it skips. An abandoned mutex (previous owner died holding it) is taken over by
///   the OS, so a crashed run can never lock out future runs.
/// - The sidecar is written best-effort AFTER the mutex is held: it is a probeable signal
///   (installers/uninstallers read it for the M7 running-job check), not the guard. Because
///   the mutex decides, a leftover or stale sidecar - including one whose PID was recycled
///   by an unrelated long-lived process - can never cause a false skip.
/// - Dispose removes the sidecar and releases the mutex. ReleaseMutex must run on the thread
///   that acquired it; every current caller (the WPF UI thread via the dispatcher sync
///   context, including headless --run-job / --run-all-scheduled awaited from OnAppStartup)
///   satisfies that. A future non-UI caller must preserve same-thread acquire/dispose.
/// - Scope: the mutex arbitrates across threads and processes. Windows mutexes are recursive
///   for the owning thread, so same-thread re-entry is not blocked here; that is safe because
///   same-process concurrent runs of one job are already prevented by the callers (the GUI's
///   _activeJobCts guard and the sequential headless loop). Cross-process contention (the
///   scheduled task vs a manual GUI run) is exactly what the mutex stops.
/// </summary>
public sealed class JobRunLock : IDisposable
{
    public const string MutexNamePrefix = @"Local\FopherSync-Job-";

    private static readonly string DefaultLockDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "FopherSync", "locks");

    private readonly Mutex _mutex;
    private readonly string _sidecarPath;
    private bool _disposed;

    private JobRunLock(Mutex mutex, string sidecarPath)
    {
        _mutex = mutex;
        _sidecarPath = sidecarPath;
    }

    /// <summary>
    /// Attempts to acquire the run lock for a job. Returns null when another run
    /// already holds it (the caller should log "already running" and skip).
    /// </summary>
    /// <param name="jobId">The job's GUID identifier (used for the mutex name and sidecar file name).</param>
    /// <param name="lockDirectory">Override for tests; defaults to %LOCALAPPDATA%\FopherSync\locks.</param>
    public static JobRunLock? TryAcquire(string jobId, string? lockDirectory = null)
    {
        if (string.IsNullOrWhiteSpace(jobId))
            throw new ArgumentException("A job id is required to acquire the run lock.", nameof(jobId));

        var lockDir = lockDirectory ?? DefaultLockDirectory;
        var sidecarPath = Path.Combine(lockDir, jobId + ".lock");

        // 1. Named mutex: the sole arbiter. Non-blocking; a second caller skips.
        var mutex = new Mutex(false, MutexNamePrefix + jobId);
        if (!mutex.WaitOne(TimeSpan.Zero))
        {
            mutex.Dispose();
            return null;
        }
        // An abandoned mutex (previous owner died) makes WaitOne return true: take over.
        // Holding the mutex means no other run of this job is active in this session, so any
        // pre-existing sidecar is stale and is simply overwritten below.

        // 2. Write our sidecar best-effort (probeable signal for installers; not the guard).
        try
        {
            Directory.CreateDirectory(lockDir);
            File.WriteAllText(sidecarPath, JsonSerializer.Serialize(new
            {
                JobId = jobId,
                Pid = Environment.ProcessId,
                StartedUtc = DateTime.UtcNow.ToString("O")
            }));
        }
        catch
        {
            // Sidecar write failure does not invalidate the run: the mutex is held.
        }

        return new JobRunLock(mutex, sidecarPath);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        // Remove the sidecar while still holding the mutex, so no other process can
        // observe a lock that is about to be released and race a stale write.
        try
        {
            if (File.Exists(_sidecarPath))
                File.Delete(_sidecarPath);
        }
        catch { /* best effort */ }

        try { _mutex.ReleaseMutex(); }
        catch (ApplicationException) { /* not owned or already released */ }

        _mutex.Dispose();
    }
}