using FopherSync.Scheduler;

namespace FopherSync.Core.Tests;

// M4(b): pure CSV classifier that finds leftover duplicate FopherSync* tasks (the forks
// the old /Create fallback could create) so consolidation can remove them. String-in,
// list-out; no real Task Scheduler is touched.
public class DuplicateTaskIdentificationTests
{
    [Fact]
    public void CanonicalTask_IsNotFlagged()
    {
        var csv = "\"FopherSync\",\"2026-12-21 03:30:00\",\"Ready\"\n";
        Assert.Empty(TaskSchedulerService.IdentifyDuplicateFopherSyncTasks(csv));
    }

    [Fact]
    public void VariantBackupTask_IsFlagged()
    {
        var csv = "\"FopherSync Backup\",\"2026-12-21 03:30:00\",\"Ready\"\n";
        var dupes = TaskSchedulerService.IdentifyDuplicateFopherSyncTasks(csv);
        Assert.Equal(new[] { "FopherSync Backup" }, dupes);
    }

    [Fact]
    public void CaseInsensitive_VariantFlagged_CanonicalNot()
    {
        var csv = "\"fophersync backup\",\"Ready\"\n\"fophersync\",\"Ready\"\n";
        var dupes = TaskSchedulerService.IdentifyDuplicateFopherSyncTasks(csv);
        Assert.Equal(new[] { "fophersync backup" }, dupes);
    }

    [Fact]
    public void UnrelatedTasks_AreIgnored()
    {
        var csv = "\"Notepad\",\"Ready\"\n\"Chrome Update Task\",\"Ready\"\n\"Microsoft\\Windows\\Defrag\",\"Ready\"\n";
        Assert.Empty(TaskSchedulerService.IdentifyDuplicateFopherSyncTasks(csv));
    }

    [Fact]
    public void QuotedNames_AreUnquoted()
    {
        var csv = "\"FopherSync Backup\",\"x\",\"Ready\"";
        var dupes = TaskSchedulerService.IdentifyDuplicateFopherSyncTasks(csv);
        Assert.Equal(new[] { "FopherSync Backup" }, dupes);
    }

    [Fact]
    public void LeadingBackslash_IsTrimmed()
    {
        var csv = "\"\\FopherSync Backup\",\"Ready\"";
        var dupes = TaskSchedulerService.IdentifyDuplicateFopherSyncTasks(csv);
        Assert.Equal(new[] { "FopherSync Backup" }, dupes);
    }

    [Fact]
    public void EmptyInput_ReturnsEmpty()
    {
        Assert.Empty(TaskSchedulerService.IdentifyDuplicateFopherSyncTasks(""));
        Assert.Empty(TaskSchedulerService.IdentifyDuplicateFopherSyncTasks("\n\n"));
    }

    [Fact]
    public void MultipleDuplicates_AllFlagged_InOrder()
    {
        var csv = "\"FopherSync\",\"Ready\"\n\"FopherSync Backup\",\"Ready\"\n\"FopherSync Old\",\"Ready\"\n\"Other\",\"Ready\"\n";
        var dupes = TaskSchedulerService.IdentifyDuplicateFopherSyncTasks(csv);
        Assert.Equal(new[] { "FopherSync Backup", "FopherSync Old" }, dupes);
    }
}