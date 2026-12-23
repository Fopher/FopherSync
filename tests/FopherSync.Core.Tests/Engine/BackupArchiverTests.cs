using FopherSync.Core.Engine;
using FopherSync.Core.Models;

namespace FopherSync.Core.Tests;

// M1 (retention clamp) + M6 (Prune suffix ordering) for BackupArchiver.
// The Prune tests create real temp directories (removed in Dispose) to verify which
// archives survive; they never touch real backup data.
public class BackupArchiverTests : IDisposable
{
    private readonly List<string> _tempDirs = new();

    public void Dispose()
    {
        foreach (var dir in _tempDirs)
        {
            try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); }
            catch { /* best-effort cleanup */ }
        }
        GC.SuppressFinalize(this);
    }

    private string NewTempParent()
    {
        var dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "fs_arch_" + Guid.NewGuid().ToString("N")));
        _tempDirs.Add(dir.FullName);
        return dir.FullName;
    }

    // ---- M1: ResolveRetention clamp (an iterating job must keep >= 1 archive) ----

    [Fact]
    public void ResolveRetention_IteratingJob_ClampsToAtLeastOne()
    {
        // KeepIterations on + retention 0 must never resolve to 0: Prune's Skip(0) would
        // delete every archive including the one just created this run.
        var global = new BackupJob { KeepIterations = true, UseGlobalRetention = true };
        Assert.Equal(1, BackupArchiver.ResolveRetention(global, globalDefault: 0));

        var perJob = new BackupJob { KeepIterations = true, UseGlobalRetention = false, RetentionCount = 0 };
        Assert.Equal(1, BackupArchiver.ResolveRetention(perJob, globalDefault: 0));
    }

    [Fact]
    public void ResolveRetention_IteratingJob_KeepsExplicitCount()
    {
        var job = new BackupJob { KeepIterations = true, UseGlobalRetention = false, RetentionCount = 5 };
        Assert.Equal(5, BackupArchiver.ResolveRetention(job, globalDefault: 0));
    }

    [Fact]
    public void ResolveRetention_NonIteratingJob_NoClamp()
    {
        // Iterations off -> prune never runs, so retention is not clamped.
        var job = new BackupJob { KeepIterations = false, UseGlobalRetention = false, RetentionCount = 0 };
        Assert.Equal(0, BackupArchiver.ResolveRetention(job, globalDefault: 0));
        job.RetentionCount = 3;
        Assert.Equal(3, BackupArchiver.ResolveRetention(job, globalDefault: 0));
    }

    [Fact]
    public void ResolveRetention_UsesGlobalDefault_WhenUseGlobalRetention()
    {
        var job = new BackupJob { KeepIterations = true, UseGlobalRetention = true, RetentionCount = 99 };
        Assert.Equal(4, BackupArchiver.ResolveRetention(job, globalDefault: 4));
    }

    [Fact]
    public void ResolveRetention_NegativeRetention_ClampsToFloor()
    {
        var off = new BackupJob { KeepIterations = false, UseGlobalRetention = false, RetentionCount = -5 };
        Assert.Equal(0, BackupArchiver.ResolveRetention(off, globalDefault: 0));
        var on = new BackupJob { KeepIterations = true, UseGlobalRetention = false, RetentionCount = -5 };
        Assert.Equal(1, BackupArchiver.ResolveRetention(on, globalDefault: 0));
    }

    // ---- M6: Prune ordering (iteration counter must compare numerically) ----

    [Fact]
    public void Prune_KeepsNewestIterations_NumericNotOrdinal()
    {
        // The core M6 fix: iteration 10/11 must rank NEWER than 2/3. Ordinal string sort
        // placed "_103045_10" before "_103045_2" ('1' < '2'), so prune deleted the newest.
        var parent = NewTempParent();
        var job = new BackupJob { DestinationPath = Path.Combine(parent, "MyBackup") };
        var names = new[]
        {
            "MyBackup_2026-12-22",            // plain date = oldest of the day
            "MyBackup_2026-12-22_103045_2",
            "MyBackup_2026-12-22_103045_3",
            "MyBackup_2026-12-22_103045_10",  // newer than _3 despite ordinal sort
            "MyBackup_2026-12-22_103045_11",  // newest
        };
        foreach (var n in names) Directory.CreateDirectory(Path.Combine(parent, n));

        BackupArchiver.Prune(job, keepCount: 2, log: null);

        // keepCount=2 -> the two newest iterations survive; the rest are deleted.
        Assert.True(Directory.Exists(Path.Combine(parent, "MyBackup_2026-12-22_103045_11")));
        Assert.True(Directory.Exists(Path.Combine(parent, "MyBackup_2026-12-22_103045_10")));
        Assert.False(Directory.Exists(Path.Combine(parent, "MyBackup_2026-12-22_103045_3")));
        Assert.False(Directory.Exists(Path.Combine(parent, "MyBackup_2026-12-22_103045_2")));
        Assert.False(Directory.Exists(Path.Combine(parent, "MyBackup_2026-12-22")));
    }

    [Fact]
    public void Prune_OrdersByDate_ThenTime_ThenIteration()
    {
        var parent = NewTempParent();
        var job = new BackupJob { DestinationPath = Path.Combine(parent, "MyBackup") };
        var names = new[]
        {
            "MyBackup_2026-12-21_090000",   // older day
            "MyBackup_2026-12-22",          // newer day, plain (oldest of the 22nd)
            "MyBackup_2026-12-22_0800",     // newer day, HHmm
            "MyBackup_2026-12-22_103045",   // newer day, HHmmss
            "MyBackup_2026-12-22_103045_2", // newer day, HHmmss iteration 2 (newest)
        };
        foreach (var n in names) Directory.CreateDirectory(Path.Combine(parent, n));

        BackupArchiver.Prune(job, keepCount: 2, log: null);

        // keepCount=2 -> the two newest of the 22nd survive (_103045_2, then _103045).
        Assert.True(Directory.Exists(Path.Combine(parent, "MyBackup_2026-12-22_103045_2")));
        Assert.True(Directory.Exists(Path.Combine(parent, "MyBackup_2026-12-22_103045")));
        Assert.False(Directory.Exists(Path.Combine(parent, "MyBackup_2026-12-22_0800")));
        Assert.False(Directory.Exists(Path.Combine(parent, "MyBackup_2026-12-22")));
        Assert.False(Directory.Exists(Path.Combine(parent, "MyBackup_2026-12-21_090000")));
    }

    [Fact]
    public void Prune_SameDayMixedLengthTimes_PrefixSortsOldestFirst()
    {
        // HHmm ("1030" = 10:30:00) vs HHmmss ("103045" = 10:30:45) on the same day: the
        // 4-char time is a prefix of the 6-char one, so ordinal comparison ranks it older.
        // Correct: 10:30:00 IS older than 10:30:45, so keepCount=1 keeps the seconds one.
        var parent = NewTempParent();
        var job = new BackupJob { DestinationPath = Path.Combine(parent, "MyBackup") };
        Directory.CreateDirectory(Path.Combine(parent, "MyBackup_2026-12-22_1030"));
        Directory.CreateDirectory(Path.Combine(parent, "MyBackup_2026-12-22_103045"));

        BackupArchiver.Prune(job, keepCount: 1, log: null);

        Assert.True(Directory.Exists(Path.Combine(parent, "MyBackup_2026-12-22_103045")));
        Assert.False(Directory.Exists(Path.Combine(parent, "MyBackup_2026-12-22_1030")));
    }

    [Fact]
    public void Prune_DoesNotTouchUnrelatedFolders()
    {
        var parent = NewTempParent();
        var job = new BackupJob { DestinationPath = Path.Combine(parent, "MyBackup") };
        Directory.CreateDirectory(Path.Combine(parent, "MyBackup_2026-12-22_103045"));
        Directory.CreateDirectory(Path.Combine(parent, "MyBackup_2026-12-22_103045_2"));
        // Unrelated folders that must never be touched (different name, and a FopherSync-ish
        // name that is not this job's).
        Directory.CreateDirectory(Path.Combine(parent, "OtherBackup_2026-12-22_103045"));
        Directory.CreateDirectory(Path.Combine(parent, "MyBackupNotes"));

        BackupArchiver.Prune(job, keepCount: 1, log: null);

        Assert.True(Directory.Exists(Path.Combine(parent, "MyBackup_2026-12-22_103045_2")));
        Assert.False(Directory.Exists(Path.Combine(parent, "MyBackup_2026-12-22_103045")));
        Assert.True(Directory.Exists(Path.Combine(parent, "OtherBackup_2026-12-22_103045")));
        Assert.True(Directory.Exists(Path.Combine(parent, "MyBackupNotes")));
    }
}
