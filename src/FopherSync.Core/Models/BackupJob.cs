namespace FopherSync.Core.Models;

public class BackupJob
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "New Backup Job";
    public string Description { get; set; } = string.Empty;

    // Paths
    public string SourcePath { get; set; } = string.Empty;
    public string DestinationPath { get; set; } = string.Empty;

    // Operational Mode
    public BackupMode Mode { get; set; } = BackupMode.Incremental;

    // Safety and Verification
    // L2: VerifyHashAfterCopy removed - dead config, never read by engine or UI.
    public bool AbortIfSourceEmpty { get; set; } = true;

    // Backup Mode & NTFS Permissions (/B /COPY:DATS /SECFIX) - requires Administrator elevation
    public bool PreserveSecurityPermissions { get; set; } = false;

    // Iterative backups: preserve the previous backup as "Name_yyyy-MM-dd" before each run
    public bool KeepIterations { get; set; } = false;
    public bool UseGlobalRetention { get; set; } = true;
    public int RetentionCount { get; set; } = 0; // Used when UseGlobalRetention is false

    // Retry settings (prevent stalling forever on open/locked files)
    public int RetryCount { get; set; } = 2;
    public int RetryWaitSeconds { get; set; } = 5;

    // Multi-threaded copying (/MT:n)
    public int ThreadCount { get; set; } = 8;

    // Exclusions
    public List<string> ExcludeFiles { get; set; } = new() { "*.tmp", "Thumbs.db", "desktop.ini" };
    public List<string> ExcludeDirectories { get; set; } = new() { "$RECYCLE.BIN", "System Volume Information", "Recovery", "node_modules" };

    // Scripts
    public string? PreBackupScript { get; set; }
    public string? PostBackupScript { get; set; }
    // M2: per-job timeout (seconds) for the pre/post backup script hooks. Default 600
    // (10 minutes); 0 disables the timeout (a script may then run until the job's
    // cancellation). Clamped to 0..86400 in the job editor.
    public int ScriptTimeoutSeconds { get; set; } = 600;

    // Scheduling & Power Management
    public bool IsScheduled { get; set; } = false;
    public ScheduleType ScheduleType { get; set; } = ScheduleType.Daily;
    public TimeSpan ScheduledTime { get; set; } = new TimeSpan(2, 0, 0); // Default 2:00 AM
    public List<DayOfWeek> ScheduledDays { get; set; } = new() { DayOfWeek.Monday, DayOfWeek.Wednesday, DayOfWeek.Friday };
    public int HourlyInterval { get; set; } = 4;
    public bool WakeToRun { get; set; } = true; // Wake PC from sleep at scheduled time
    // L2: per-job CatchupIfMissed removed - never read; StartWhenAvailable is
    // clamped true by TaskXmlMerger (H4 decision), so a per-job toggle could
    // never take effect.
    public bool SleepAfterComplete { get; set; } = false; // Put PC to sleep when backup finishes

    // Metadata
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? LastRunAt { get; set; }
    public JobStatus LastRunStatus { get; set; } = JobStatus.Idle;
    public string? LastRunMessage { get; set; }
}

public enum ScheduleType
{
    Daily,
    Weekly,
    Hourly
}
