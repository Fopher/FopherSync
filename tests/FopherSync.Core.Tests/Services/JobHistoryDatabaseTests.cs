using FopherSync.Core.Models;
using FopherSync.Core.Services;

namespace FopherSync.Core.Tests;

// L3: RunHistory retention pruning. Each test uses its own temp SQLite file; records
// are inserted through the public API and pruned by re-opening the database.
public class JobHistoryDatabaseTests : IDisposable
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

    private string NewDbPath()
    {
        var dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "fs_hist_" + Guid.NewGuid().ToString("N")));
        _tempDirs.Add(dir.FullName);
        return Path.Combine(dir.FullName, "history.db");
    }

    private static JobRunRecord MakeRecord(string jobId, DateTime startTimeUtc) => new()
    {
        JobId = jobId,
        JobName = "Test Job",
        StartTime = startTimeUtc,
        EndTime = startTimeUtc.AddSeconds(5),
        DurationSeconds = 5,
        Status = JobStatus.Success,
        ExitCode = 1,
        ExitSummary = "ok",
        FilesCopied = 1,
        FilesTotal = 1,
        BytesTransferred = 10,
        ErrorCount = 0,
        WasDryRun = false
    };

    [Fact]
    public async Task Prune_OldRecordsDeleted_RecentKept()
    {
        var dbPath = NewDbPath();
        var db = new JobHistoryDatabase(dbPath);
        await db.InsertRunRecordAsync(MakeRecord("job-old", DateTime.UtcNow.AddDays(-100)));
        await db.InsertRunRecordAsync(MakeRecord("job-recent", DateTime.UtcNow.AddHours(-1)));

        // Re-opening prunes on construction.
        var db2 = new JobHistoryDatabase(dbPath);
        var runs = await db2.GetRecentRunsAsync(limit: 50);

        Assert.Single(runs);
        Assert.Equal("job-recent", runs[0].JobId);
    }

    [Fact]
    public async Task Prune_BoundaryInsideWindow_Kept_OutsideDeleted()
    {
        var dbPath = NewDbPath();
        var db = new JobHistoryDatabase(dbPath);
        await db.InsertRunRecordAsync(MakeRecord("job-edge", DateTime.UtcNow.AddDays(-(JobHistoryDatabase.RetentionDays - 1)))); // 89 days: inside
        await db.InsertRunRecordAsync(MakeRecord("job-out", DateTime.UtcNow.AddDays(-(JobHistoryDatabase.RetentionDays + 1))));  // 91 days: outside

        var db2 = new JobHistoryDatabase(dbPath);
        var runs = await db2.GetRecentRunsAsync(limit: 50);

        Assert.Single(runs);
        Assert.Equal("job-edge", runs[0].JobId);
    }

    [Fact]
    public async Task Prune_FreshDatabase_NoRecords_NoError()
    {
        var dbPath = NewDbPath();
        var db = new JobHistoryDatabase(dbPath);
        var runs = await db.GetRecentRunsAsync(limit: 50);
        Assert.Empty(runs);
    }
}
