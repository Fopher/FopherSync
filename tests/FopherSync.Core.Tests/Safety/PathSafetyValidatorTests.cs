using FopherSync.Core.Models;
using FopherSync.Core.Safety;

namespace FopherSync.Core.Tests;

// Tests for the seven PathSafetyValidator guards, including a regression test for the
// root-drive bypass: NormalizePath used to resolve a bare drive root ("C:\") to the
// current-working-directory path via Path.GetFullPath, so Guard 4 (root-drive protection)
// never fired when the process CWD was on that drive.
public class PathSafetyValidatorTests : IDisposable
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
                // best-effort cleanup of temp probe directories
            }
        }
        GC.SuppressFinalize(this);
    }

    private string NewTempDir(bool withFile = true)
    {
        var dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "fs_tests_" + Guid.NewGuid().ToString("N")));
        _tempDirs.Add(dir.FullName);
        if (withFile)
            File.WriteAllText(Path.Combine(dir.FullName, "probe.txt"), "data");
        return dir.FullName;
    }

    private static BackupJob Job(string src, string dst, BackupMode mode = BackupMode.Incremental)
    {
        return new BackupJob { SourcePath = src, DestinationPath = dst, Mode = mode };
    }

    [Fact]
    public void Guard1_IdenticalPaths_Throws()
    {
        var dir = NewTempDir();
        var ex = Assert.Throws<SafetyGuardException>(() => PathSafetyValidator.ValidateJobSafety(Job(dir, dir)));
        Assert.Equal("IdenticalPaths", ex.RuleName);
    }

    [Fact]
    public void Guard2_DestinationInsideSource_Throws()
    {
        var src = NewTempDir();
        var dst = Path.Combine(src, "sub");
        var ex = Assert.Throws<SafetyGuardException>(() => PathSafetyValidator.ValidateJobSafety(Job(src, dst)));
        Assert.Equal("DestinationInsideSource", ex.RuleName);
    }

    [Fact]
    public void Guard3_SourceInsideDestination_Mirror_Throws()
    {
        var dst = NewTempDir();
        var src = Path.Combine(dst, "sub"); // source nested inside destination
        var ex = Assert.Throws<SafetyGuardException>(() => PathSafetyValidator.ValidateJobSafety(Job(src, dst, BackupMode.Mirror)));
        Assert.Equal("SourceInsideDestination", ex.RuleName);
    }

    [Fact]
    public void Guard4_CrossDriveRootDestination_Mirror_ThrowsRootDriveProtection()
    {
        // Destination is a drive root on a different drive than the source, so Guard 3
        // (source inside dest) does not fire and Guard 4 (root-drive protection) must.
        var src = NewTempDir();
        var ex = Assert.Throws<SafetyGuardException>(() => PathSafetyValidator.ValidateJobSafety(Job(src, @"Z:\", BackupMode.Mirror)));
        Assert.Equal("RootDriveProtection", ex.RuleName);
    }

    [Fact]
    public void Guard4_MoveToCrossDriveRoot_ThrowsRootDriveProtection()
    {
        var src = NewTempDir();
        var ex = Assert.Throws<SafetyGuardException>(() => PathSafetyValidator.ValidateJobSafety(Job(src, @"Z:\", BackupMode.Move)));
        Assert.Equal("RootDriveProtection", ex.RuleName);
    }

    [Fact]
    public void Regression_MirrorToCwdDriveRoot_IsBlocked_NotSilentlyAccepted()
    {
        // Regression for the confirmed bypass. NormalizePath must keep a drive root as a
        // root so the guards recognize it; previously "C:\" collapsed to the CWD path and
        // the job slipped through every guard. The job must now be blocked (throw), never
        // silently accepted. The specific rule varies with drive layout (SourceInsideDestination
        // when the source shares the root's drive, RootDriveProtection otherwise); either way
        // a SafetyGuardException must be raised.
        var cwdDriveRoot = Path.GetPathRoot(Environment.CurrentDirectory)!;
        var src = NewTempDir(); // temp source lives on the system drive
        Assert.Throws<SafetyGuardException>(() => PathSafetyValidator.ValidateJobSafety(Job(src, cwdDriveRoot, BackupMode.Mirror)));
    }

    [Fact]
    public void Guard5_DestinationInsideProtectedSystemFolder_Throws()
    {
        var src = NewTempDir();
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var dst = Path.Combine(windows, "fs_guard5_probe_nonexistent"); // string only; never created
        var ex = Assert.Throws<SafetyGuardException>(() => PathSafetyValidator.ValidateJobSafety(Job(src, dst)));
        Assert.Equal("ProtectedSystemFolder", ex.RuleName);
    }

    [Fact]
    public void Guard6_NonexistentSource_Throws()
    {
        var dst = NewTempDir();
        var missing = Path.Combine(Path.GetTempPath(), "fs_missing_" + Guid.NewGuid().ToString("N")); // never created
        var ex = Assert.Throws<SafetyGuardException>(() => PathSafetyValidator.ValidateJobSafety(Job(missing, dst)));
        Assert.Equal("SourceNotFound", ex.RuleName);
    }

    [Fact]
    public void Guard7_MirrorWithEmptySource_Throws()
    {
        var src = NewTempDir(withFile: false); // empty directory
        var dst = NewTempDir();
        var ex = Assert.Throws<SafetyGuardException>(() => PathSafetyValidator.ValidateJobSafety(Job(src, dst, BackupMode.Mirror)));
        Assert.Equal("EmptySourceProtection", ex.RuleName);
    }

    [Fact]
    public void ValidJob_Incremental_PassesAllGuards()
    {
        var src = NewTempDir();
        var dst = NewTempDir();
        // Distinct existing dirs, non-empty source, non-root destination: must not throw.
        PathSafetyValidator.ValidateJobSafety(Job(src, dst, BackupMode.Incremental));
    }

    [Fact]
    public void ValidJob_MirrorDistinctNonRoot_PassesAllGuards()
    {
        var src = NewTempDir();
        var dst = NewTempDir();
        PathSafetyValidator.ValidateJobSafety(Job(src, dst, BackupMode.Mirror));
    }
}
