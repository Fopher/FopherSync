using System.Globalization;
using Microsoft.Data.Sqlite;
using FopherSync.Core.Models;

namespace FopherSync.Core.Services;

public class JobHistoryDatabase
{
    private readonly string _connectionString;

    /// <summary>L3: run-history retention window. Records older than this are pruned on open.</summary>
    public const int RetentionDays = 90;

    public JobHistoryDatabase(string dbPath)
    {
        var dir = Path.GetDirectoryName(dbPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadWriteCreate
        }.ToString();

        InitializeDatabase();
    }

    // L4: stored timestamps are ALWAYS UTC. "o" only appends the "Z" marker when the
    // value's Kind is Utc; a Local value would instead carry a "-05:00"-style offset,
    // breaking the fixed-width lexicographic ordering that PruneOldRecords and the
    // $Since filter compare StartTime against. Normalize every Kind to UTC first.
    private static string FormatStoredTime(DateTime value) => value.Kind switch
    {
        DateTimeKind.Utc => value.ToString("o", CultureInfo.InvariantCulture),
        DateTimeKind.Local => value.ToUniversalTime().ToString("o", CultureInfo.InvariantCulture),
        _ => DateTime.SpecifyKind(value, DateTimeKind.Utc).ToString("o", CultureInfo.InvariantCulture)
    };

    // L4: parse stored timestamps with RoundtripKind so the trailing "Z" restores
    // DateTimeKind.Utc (a plain DateTime.Parse would silently convert to local time
    // and return Kind=Local). Every writer in this codebase uses DateTime.UtcNow, so
    // all rows carry "Z"; a hypothetical Kind-less string stays Unspecified and
    // TimeZoneHelper already treats that defensively as UTC.
    private static DateTime ParseStoredTime(string raw) =>
        DateTime.Parse(raw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);

    private void InitializeDatabase()
    {
        using var conn = new SqliteConnection(_connectionString);
        conn.Open();

        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS RunHistory (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                JobId TEXT NOT NULL,
                JobName TEXT NOT NULL,
                StartTime TEXT NOT NULL,
                EndTime TEXT NOT NULL,
                DurationSeconds REAL NOT NULL,
                Status INTEGER NOT NULL,
                ExitCode INTEGER NOT NULL,
                ExitSummary TEXT NOT NULL,
                FilesCopied INTEGER NOT NULL,
                FilesTotal INTEGER NOT NULL,
                BytesTransferred INTEGER NOT NULL,
                ErrorCount INTEGER NOT NULL,
                WasDryRun INTEGER NOT NULL,
                LogFilePath TEXT,
                ErrorDetails TEXT
            );

            CREATE INDEX IF NOT EXISTS idx_runhistory_jobid ON RunHistory(JobId);
            CREATE INDEX IF NOT EXISTS idx_runhistory_starttime ON RunHistory(StartTime DESC);
        """;
        cmd.ExecuteNonQuery();

        // L3: RunHistory is append-only; prune old records on open so it cannot grow forever.
        // Best effort (M5 gate M-2): housekeeping must never break GUI startup or a headless
        // run - a SQLITE_BUSY or any other failure here simply defers pruning to the next open.
        try { PruneOldRecords(conn); }
        catch { /* best effort */ }
    }

    /// <summary>
    /// L3: deletes run-history records older than <see cref="RetentionDays"/> days.
    /// StartTime is stored as an ISO-8601 UTC string with a "Z" marker ("o" format via
    /// FormatStoredTime), so a lexicographic cutoff comparison is chronologically
    /// correct for the fixed-width UTC format.
    /// </summary>
    private void PruneOldRecords(SqliteConnection conn)
    {
        var cutoff = FormatStoredTime(DateTime.UtcNow.AddDays(-RetentionDays));
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM RunHistory WHERE StartTime < $Cutoff;";
        cmd.Parameters.AddWithValue("$Cutoff", cutoff);
        cmd.ExecuteNonQuery();
    }

    public async Task InsertRunRecordAsync(JobRunRecord record)
    {
        using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync();

        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO RunHistory (
                JobId, JobName, StartTime, EndTime, DurationSeconds,
                Status, ExitCode, ExitSummary, FilesCopied, FilesTotal,
                BytesTransferred, ErrorCount, WasDryRun, LogFilePath, ErrorDetails
            ) VALUES (
                $JobId, $JobName, $StartTime, $EndTime, $DurationSeconds,
                $Status, $ExitCode, $ExitSummary, $FilesCopied, $FilesTotal,
                $BytesTransferred, $ErrorCount, $WasDryRun, $LogFilePath, $ErrorDetails
            );
        """;

        cmd.Parameters.AddWithValue("$JobId", record.JobId);
        cmd.Parameters.AddWithValue("$JobName", record.JobName);
        cmd.Parameters.AddWithValue("$StartTime", FormatStoredTime(record.StartTime));
        cmd.Parameters.AddWithValue("$EndTime", FormatStoredTime(record.EndTime));
        cmd.Parameters.AddWithValue("$DurationSeconds", record.DurationSeconds);
        cmd.Parameters.AddWithValue("$Status", (int)record.Status);
        cmd.Parameters.AddWithValue("$ExitCode", record.ExitCode);
        cmd.Parameters.AddWithValue("$ExitSummary", record.ExitSummary);
        cmd.Parameters.AddWithValue("$FilesCopied", record.FilesCopied);
        cmd.Parameters.AddWithValue("$FilesTotal", record.FilesTotal);
        cmd.Parameters.AddWithValue("$BytesTransferred", record.BytesTransferred);
        cmd.Parameters.AddWithValue("$ErrorCount", record.ErrorCount);
        cmd.Parameters.AddWithValue("$WasDryRun", record.WasDryRun ? 1 : 0);
        cmd.Parameters.AddWithValue("$LogFilePath", (object?)record.LogFilePath ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$ErrorDetails", (object?)record.ErrorDetails ?? DBNull.Value);

        await cmd.ExecuteNonQueryAsync();
    }

    public async Task<List<JobRunRecord>> GetRecentRunsAsync(int limit = 50, string? jobId = null)
    {
        return await GetRunsFilteredAsync(since: null, jobId: jobId, limit: limit);
    }

    public async Task<List<JobRunRecord>> GetRunsFilteredAsync(DateTime? since = null, string? jobId = null, int limit = 200)
    {
        var results = new List<JobRunRecord>();

        using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync();

        using var cmd = conn.CreateCommand();
        var conditions = new List<string>();

        if (!string.IsNullOrEmpty(jobId))
        {
            conditions.Add("JobId = $JobId");
            cmd.Parameters.AddWithValue("$JobId", jobId);
        }

        if (since.HasValue)
        {
            conditions.Add("StartTime >= $Since");
            // L4: callers may pass local wall time (e.g. MainWindow's 7-day filter uses
            // DateTime.Now); normalize to the stored UTC "Z" form before comparing.
            cmd.Parameters.AddWithValue("$Since", FormatStoredTime(since.Value));
        }

        var whereClause = conditions.Count > 0 ? "WHERE " + string.Join(" AND ", conditions) : "";
        cmd.CommandText = $"""
            SELECT Id, JobId, JobName, StartTime, EndTime, DurationSeconds,
                   Status, ExitCode, ExitSummary, FilesCopied, FilesTotal,
                   BytesTransferred, ErrorCount, WasDryRun, LogFilePath, ErrorDetails
            FROM RunHistory
            {whereClause}
            ORDER BY StartTime DESC
            LIMIT $Limit;
        """;

        cmd.Parameters.AddWithValue("$Limit", limit);

        using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            results.Add(new JobRunRecord
            {
                Id = reader.GetInt64(0),
                JobId = reader.GetString(1),
                JobName = reader.GetString(2),
                StartTime = ParseStoredTime(reader.GetString(3)),
                EndTime = ParseStoredTime(reader.GetString(4)),
                DurationSeconds = reader.GetDouble(5),
                Status = (JobStatus)reader.GetInt32(6),
                ExitCode = reader.GetInt32(7),
                ExitSummary = reader.GetString(8),
                FilesCopied = reader.GetInt64(9),
                FilesTotal = reader.GetInt64(10),
                BytesTransferred = reader.GetInt64(11),
                ErrorCount = reader.GetInt64(12),
                WasDryRun = reader.GetInt32(13) == 1,
                LogFilePath = reader.IsDBNull(14) ? string.Empty : reader.GetString(14),
                ErrorDetails = reader.IsDBNull(15) ? string.Empty : reader.GetString(15)
            });
        }

        return results;
    }
}
