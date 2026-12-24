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

    // ---- L4: timestamp Kind round-trip ----

    [Fact]
    public async Task StoredTimes_RoundTripAsUtc_WithExplicitKind()
    {
        // L4: stored timestamps must come back as DateTimeKind.Utc with the same instant.
        var dbPath = NewDbPath();
        var db = new JobHistoryDatabase(dbPath);
        var startUtc = new DateTime(2026, 12, 23, 2, 0, 0, DateTimeKind.Utc);
        await db.InsertRunRecordAsync(MakeRecord("job-kind", startUtc));

        var db2 = new JobHistoryDatabase(dbPath);
        var runs = await db2.GetRecentRunsAsync(limit: 10);

        var record = Assert.Single(runs);
        Assert.Equal(DateTimeKind.Utc, record.StartTime.Kind);
        Assert.Equal(DateTimeKind.Utc, record.EndTime.Kind);
        Assert.Equal(startUtc, record.StartTime);
        Assert.Equal(startUtc.AddSeconds(5), record.EndTime);
    }

    [Fact]
    public async Task LocalKindInput_IsNormalizedToUtcOnStorage()
    {
        // L4: a Local-kind record (e.g. a caller that forgot to convert) must be stored
        // as UTC, not as a local wall time with an offset suffix that breaks the
        // fixed-width lexicographic ordering the prune and filters rely on.
        var dbPath = NewDbPath();
        var db = new JobHistoryDatabase(dbPath);
        var startUtc = new DateTime(2026, 12, 23, 2, 0, 0, DateTimeKind.Utc);
        var localStart = startUtc.ToLocalTime();
        Assert.Equal(DateTimeKind.Local, localStart.Kind);
        await db.InsertRunRecordAsync(MakeRecord("job-local", localStart));

        var db2 = new JobHistoryDatabase(dbPath);
        var runs = await db2.GetRecentRunsAsync(limit: 10);
        var record = Assert.Single(runs);
        Assert.Equal(DateTimeKind.Utc, record.StartTime.Kind);
        Assert.Equal(startUtc, record.StartTime); // same instant, normalized
    }

    [Fact]
    public async Task SinceFilter_LocalKindInput_MatchesUtcStoredRows()
    {
        // L4/M9: the 7-day history filter passes DateTime.Now (Local kind); the filter
        // must normalize it to UTC so recent UTC rows are not excluded by the mismatch.
        var dbPath = NewDbPath();
        var db = new JobHistoryDatabase(dbPath);
        await db.InsertRunRecordAsync(MakeRecord("job-now", DateTime.UtcNow.AddHours(-1)));

        var db2 = new JobHistoryDatabase(dbPath);
        var runs = await db2.GetRunsFilteredAsync(since: DateTime.Now.AddDays(-7), jobId: null, limit: 10);

        var record = Assert.Single(runs);
        Assert.Equal("job-now", record.JobId);
    }
}
