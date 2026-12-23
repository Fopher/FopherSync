using FopherSync.Core.Models;

namespace FopherSync.Core.Tests;

// Pins the model defaults the plan binds: retention stays 0 (user decision 2026-12-18:
// "The default should be zero and it should turn on retention and extra backups if they
// want"), iterations stay opt-in, and the new script-hook timeout defaults to 600s (M2).
public class BackupJobDefaultsTests
{
    [Fact]
    public void NewJob_RetentionDefaultsStayZero()
    {
        var job = new BackupJob();
        Assert.Equal(0, job.RetentionCount);
        Assert.True(job.UseGlobalRetention);
    }

    [Fact]
    public void NewJob_IterationsStayOptIn()
    {
        var job = new BackupJob();
        Assert.False(job.KeepIterations);
    }

    [Fact]
    public void NewJob_ScriptTimeoutDefaultsTo600()
    {
        var job = new BackupJob();
        Assert.Equal(600, job.ScriptTimeoutSeconds);
    }
}
