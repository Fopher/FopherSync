using FopherSync.Core.Engine;

namespace FopherSync.Core.Tests;

// H5: per-job run lock. The named mutex is the sole arbiter; the sidecar is a probeable
// signal written after acquisition (never read to decide), so a stale/recycled-PID sidecar
// can never cause a false skip. Tests use injected lock directories and GUID job ids, so
// they are parallel-safe.
public class JobRunLockTests : IDisposable
{
    private readonly List<string> _tempDirs = new();

    public void Dispose()
    {
        foreach (var dir in _tempDirs)
        {
            try
            {
                if (Directory.Exists(dir))
                    Directory.Delete(dir, recursive: true);
            }
            catch
            {
                // best-effort cleanup of temp lock directories
            }
        }
        GC.SuppressFinalize(this);
    }

    private string NewLockDir()
    {
        var dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "fs_lock_" + Guid.NewGuid().ToString("N")));
        _tempDirs.Add(dir.FullName);
        return dir.FullName;
    }

    [Fact]
    public void TryAcquire_FirstSucceeds_WritesSidecar_SecondFails_ThirdSucceedsAfterDispose()
    {
        var dir = NewLockDir();
        var jobId = Guid.NewGuid().ToString();

        var first = JobRunLock.TryAcquire(jobId, dir);
        Assert.NotNull(first);

        // The sidecar exists and carries the job id + this process's (live) pid.
        var sidecar = Path.Combine(dir, jobId + ".lock");
        Assert.True(File.Exists(sidecar));
        var json = File.ReadAllText(sidecar);
        Assert.Contains(jobId, json);
        Assert.Contains(Environment.ProcessId.ToString(), json);

        // A concurrent caller on a DIFFERENT thread is blocked by the mutex. (Windows
        // mutexes are recursive for the owning thread, and same-process concurrent runs of
        // one job are already impossible - the GUI's _activeJobCts guard rejects them and
        // the headless loop is sequential - so the realistic contention is cross-thread /
        // cross-process, e.g. the scheduled task vs a manual GUI run, which the mutex handles.)
        JobRunLock? second = null;
        var thread = new Thread(() => second = JobRunLock.TryAcquire(jobId, dir));
        thread.Start();
        thread.Join();
        Assert.Null(second);

        first!.Dispose();

        // Dispose removes the sidecar and releases the mutex: re-acquire succeeds.
        Assert.False(File.Exists(sidecar));
        var third = JobRunLock.TryAcquire(jobId, dir);
        Assert.NotNull(third);
        third!.Dispose();
    }

    [Fact]
    public void TryAcquire_DifferentJobs_HoldIndependentLocks()
    {
        var dir = NewLockDir();
        var jobA = Guid.NewGuid().ToString();
        var jobB = Guid.NewGuid().ToString();

        var lockA = JobRunLock.TryAcquire(jobA, dir);
        var lockB = JobRunLock.TryAcquire(jobB, dir);

        Assert.NotNull(lockA);
        Assert.NotNull(lockB);

        lockA!.Dispose();
        lockB!.Dispose();
    }

    [Fact]
    public void TryAcquire_SidecarMissingButMutexHeld_SecondStillFails()
    {
        var dir = NewLockDir();
        var jobId = Guid.NewGuid().ToString();

        var first = JobRunLock.TryAcquire(jobId, dir);
        Assert.NotNull(first);

        // Simulate sidecar loss: the mutex alone must still block a second caller.
        File.Delete(Path.Combine(dir, jobId + ".lock"));

        // Mutexes are recursive for the OWNING thread, so the second attempt must come
        // from a different thread to prove the mutex (not the sidecar) is the arbiter.
        // Real concurrent runs always do: the scheduled task is a separate process,
        // and GUI + headless runs use different threads.
        JobRunLock? second = null;
        var thread = new Thread(() => second = JobRunLock.TryAcquire(jobId, dir));
        thread.Start();
        thread.Join();

        Assert.Null(second);

        first!.Dispose();
    }

    [Fact]
    public void TryAcquire_LeftoverSidecarWithLivePid_DoesNotBlockAcquire_WhenMutexFree()
    {
        var dir = NewLockDir();
        var jobId = Guid.NewGuid().ToString();
        Directory.CreateDirectory(dir);

        // Simulate a false-positive sidecar: it claims a LIVE pid (here this process, as if
        // the pid had been recycled by an unrelated long-lived process), but the mutex is
        // free. The mutex is the sole arbiter and the sidecar is never read to decide, so
        // this leftover must NOT cause a false skip. (Under the old sidecar-first logic this
        // returned null and the job would have been skipped forever.)
        File.WriteAllText(Path.Combine(dir, jobId + ".lock"),
            $"{{\"JobId\":\"{jobId}\",\"Pid\":{Environment.ProcessId},\"StartedUtc\":\"2026-12-20T00:00:00Z\"}}");

        var acquired = JobRunLock.TryAcquire(jobId, dir);

        Assert.NotNull(acquired); // mutex free -> acquire succeeds; sidecar overwritten
        acquired!.Dispose();
    }

    [Fact]
    public void TryAcquire_UnparseableSidecar_DoesNotBlockAcquire_WhenMutexFree()
    {
        var dir = NewLockDir();
        var jobId = Guid.NewGuid().ToString();
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, jobId + ".lock"), "not json at all");

        var acquired = JobRunLock.TryAcquire(jobId, dir);

        Assert.NotNull(acquired); // sidecar not read during acquire; mutex free -> succeeds
        acquired!.Dispose();
    }

    [Fact]
    public void TryAcquire_EmptyJobId_Throws()
    {
        var dir = NewLockDir();
        Assert.Throws<ArgumentException>(() => JobRunLock.TryAcquire("", dir));
    }
}