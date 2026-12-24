using System.Diagnostics;
using System.Text;
using FopherSync.Core.Engine;
using FopherSync.Core.Models;

namespace FopherSync.Core.Tests;

// M2 (script-hook timeout / truthful outcomes) + L3 (log-buffer cap) for RoboCopyRunner.
// The script tests launch real cmd.exe batch files in temp dirs; the e2e tests drive the
// public RunJobAsync so the pre/post-script wiring is covered end to end.
public class RoboCopyRunnerTests : IDisposable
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

    private string NewTempDir(string prefix)
    {
        var dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), prefix + Guid.NewGuid().ToString("N")));
        _tempDirs.Add(dir.FullName);
        return dir.FullName;
    }

    private static string WriteBat(string dir, string name, string body)
    {
        var path = Path.Combine(dir, name);
        File.WriteAllText(path, "@echo off\r\n" + body + "\r\n");
        return path;
    }

    // ---- M2: ExecuteScriptAsync outcomes (unit, internal) ----

    [Fact]
    public async Task ExecuteScript_ExitZero_ReturnsSuccess()
    {
        var dir = NewTempDir("fs_script_");
        var bat = WriteBat(dir, "ok.bat", "exit /b 0");
        var outcome = await RoboCopyRunner.ExecuteScriptAsync(bat, timeoutSeconds: 30, CancellationToken.None);
        Assert.Equal(RoboCopyRunner.ScriptOutcome.Success, outcome);
    }

    [Fact]
    public async Task ExecuteScript_NonZeroExit_ReturnsFailed()
    {
        var dir = NewTempDir("fs_script_");
        var bat = WriteBat(dir, "fail.bat", "exit /b 1");
        var outcome = await RoboCopyRunner.ExecuteScriptAsync(bat, timeoutSeconds: 30, CancellationToken.None);
        Assert.Equal(RoboCopyRunner.ScriptOutcome.Failed, outcome);
    }

    [Fact]
    public async Task ExecuteScript_ExceedsTimeout_ReturnsTimedOut()
    {
        // ~7s script with a 1s timeout: must come back TimedOut quickly (process tree
        // killed at the limit), not hang until the script finishes.
        var dir = NewTempDir("fs_script_");
        var bat = WriteBat(dir, "hang.bat", "ping -n 8 127.0.0.1 >nul");
        var sw = Stopwatch.StartNew();
        var outcome = await RoboCopyRunner.ExecuteScriptAsync(bat, timeoutSeconds: 1, CancellationToken.None);
        sw.Stop();
        Assert.Equal(RoboCopyRunner.ScriptOutcome.TimedOut, outcome);
        Assert.True(sw.Elapsed.TotalSeconds < 6, $"timeout took {sw.Elapsed.TotalSeconds:F1}s; expected the kill near 1s");
    }

    [Fact]
    public async Task ExecuteScript_UserCancel_ReturnsCancelled_NotTimedOut()
    {
        // No timeout (0 disables it); cancel mid-script. M2's truthful messaging depends
        // on distinguishing a user cancel from a timeout.
        var dir = NewTempDir("fs_script_");
        var bat = WriteBat(dir, "long.bat", "ping -n 12 127.0.0.1 >nul"); // ~11s
        using var cts = new CancellationTokenSource();
        cts.CancelAfter(TimeSpan.FromMilliseconds(500));
        var outcome = await RoboCopyRunner.ExecuteScriptAsync(bat, timeoutSeconds: 0, cts.Token);
        Assert.Equal(RoboCopyRunner.ScriptOutcome.Cancelled, outcome);
    }

    [Fact]
    public async Task ExecuteScript_MissingScriptFile_ReturnsFailed()
    {
        var dir = NewTempDir("fs_script_");
        var missing = Path.Combine(dir, "does_not_exist.bat");
        var outcome = await RoboCopyRunner.ExecuteScriptAsync(missing, timeoutSeconds: 30, CancellationToken.None);
        Assert.Equal(RoboCopyRunner.ScriptOutcome.Failed, outcome);
    }

    // ---- M2: RunJobAsync wiring (e2e, public API) ----

    [Fact]
    public async Task RunJob_PreScriptTimeout_FailsJobWithTruthfulMessage()
    {
        var dir = NewTempDir("fs_e2e_");
        var src = Directory.CreateDirectory(Path.Combine(dir, "src")).FullName;
        File.WriteAllText(Path.Combine(src, "a.txt"), "hello");
        var dst = Directory.CreateDirectory(Path.Combine(dir, "dst")).FullName;
        var logDir = Path.Combine(dir, "logs");
        var bat = WriteBat(dir, "hang.bat", "ping -n 8 127.0.0.1 >nul");

        var job = new BackupJob
        {
            Name = "E2E PreScript Timeout",
            SourcePath = src,
            DestinationPath = dst,
            PreBackupScript = bat,
            ScriptTimeoutSeconds = 1,
            KeepIterations = false
        };

        var runner = new RoboCopyRunner();
        var record = await runner.RunJobAsync(job, logDir, isDryRun: false, cancellationToken: default, defaultRetention: 5);

        Assert.Equal(JobStatus.Failed, record.Status);
        Assert.Contains("timed out after 1s", record.ExitSummary);
        Assert.DoesNotContain("failed or timed out", record.ExitSummary); // the old untruthful phrasing is gone
        Assert.Contains("timeout", record.ErrorDetails, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task RunJob_PostScriptFailure_IsWarningNeverJobFailure()
    {
        var dir = NewTempDir("fs_e2e_");
        var src = Directory.CreateDirectory(Path.Combine(dir, "src")).FullName;
        File.WriteAllText(Path.Combine(src, "a.txt"), "hello");
        var dst = Directory.CreateDirectory(Path.Combine(dir, "dst")).FullName;
        var logDir = Path.Combine(dir, "logs");
        var bat = WriteBat(dir, "fail.bat", "exit /b 1");

        var job = new BackupJob
        {
            Name = "E2E PostScript Warning",
            SourcePath = src,
            DestinationPath = dst,
            PostBackupScript = bat,
            ScriptTimeoutSeconds = 60,
            KeepIterations = false
        };

        var runner = new RoboCopyRunner();
        // Real run in temp dirs (robocopy /E copies one file src->dst, harmless); the point
        // is the post-script gate: the backup already succeeded, so a post-script problem
        // must never fail the job. M9/(15): scripts only execute on real runs now, so this
        // can no longer ride the isDryRun path.
        var record = await runner.RunJobAsync(job, logDir, isDryRun: false, cancellationToken: default, defaultRetention: 5);

        Assert.NotEqual(JobStatus.Failed, record.Status);
        Assert.Contains("Post-backup script", record.ExitSummary);
        // M9/(14): the Failed outcome is worded generically (launch failure OR non-zero exit).
        Assert.Contains("failed or could not be started", record.ExitSummary);
        Assert.DoesNotContain("non-zero exit code", record.ExitSummary);
    }

    [Fact]
    public async Task RunJob_DryRun_SkipsScriptHooks()
    {
        // M9/(15): a dry run must never execute real scripts (a preview cannot run
        // user code); both hooks are acknowledged with a skip line instead.
        var dir = NewTempDir("fs_e2e_");
        var src = Directory.CreateDirectory(Path.Combine(dir, "src")).FullName;
        File.WriteAllText(Path.Combine(src, "a.txt"), "hello");
        var dst = Directory.CreateDirectory(Path.Combine(dir, "dst")).FullName;
        var logDir = Path.Combine(dir, "logs");
        var marker = Path.Combine(dir, "hook_ran.txt");
        var bat = WriteBat(dir, "marker.bat", $"echo ran > \"{marker}\"");

        var job = new BackupJob
        {
            Name = "E2E DryRun ScriptSkip",
            SourcePath = src,
            DestinationPath = dst,
            PreBackupScript = bat,
            PostBackupScript = bat,
            ScriptTimeoutSeconds = 30,
            KeepIterations = false
        };

        var lines = new List<string>();
        var runner = new RoboCopyRunner();
        runner.OnOutputLine += lines.Add;
        var record = await runner.RunJobAsync(job, logDir, isDryRun: true, cancellationToken: default, defaultRetention: 5);

        Assert.False(File.Exists(marker), "a dry run must not execute script hooks");
        Assert.Contains(lines, l => l.Contains("[PRE-SCRIPT] Skipped"));
        Assert.Contains(lines, l => l.Contains("[POST-SCRIPT] Skipped"));
        Assert.NotEqual(JobStatus.Failed, record.Status);
    }

    [Fact]
    public async Task ExecuteScript_AlreadyCancelled_ReturnsCancelled_WithoutLaunching()
    {
        // M9/(20): an already-cancelled caller token must not launch a process at all
        // (fail fast instead of launching just to kill immediately).
        var dir = NewTempDir("fs_script_");
        var marker = Path.Combine(dir, "ran.txt");
        var bat = WriteBat(dir, "marker.bat", $"echo ran > \"{marker}\"");

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var outcome = await RoboCopyRunner.ExecuteScriptAsync(bat, timeoutSeconds: 30, cts.Token);

        Assert.Equal(RoboCopyRunner.ScriptOutcome.Cancelled, outcome);
        await Task.Delay(200); // give any stray launch a chance to appear
        Assert.False(File.Exists(marker), "the script must not launch on an already-cancelled token");
    }

    [Fact]
    public async Task ExecuteScript_TreeKill_KillsSpawnedChildToo()
    {
        // M9/(17): after a timeout tree-kill, the script's spawned child must die too.
        // The child writes its own PID file; the test then proves that PID is gone.
        var dir = NewTempDir("fs_script_");
        var pidFile = Path.Combine(dir, "child_pid.txt");
        var childBat = WriteBat(dir, "child.bat",
            $"powershell -NoProfile -Command \"$PID | Set-Content -Path '{pidFile}' -Encoding ascii; Start-Sleep -Seconds 30\"");
        var parentBat = WriteBat(dir, "parent.bat",
            $"start \"\" /min cmd /c \"{childBat}\" & ping -n 12 127.0.0.1 >nul");

        // 6s timeout: long enough for the spawned PowerShell child to boot and write
        // its PID file (~1-2s), short enough to keep the test quick.
        var outcome = await RoboCopyRunner.ExecuteScriptAsync(parentBat, timeoutSeconds: 6, CancellationToken.None);
        Assert.Equal(RoboCopyRunner.ScriptOutcome.TimedOut, outcome);

        // The PID file should already exist (the child wrote it before the kill).
        DateTime deadline = DateTime.UtcNow.AddSeconds(5);
        while (!File.Exists(pidFile) && DateTime.UtcNow < deadline)
            await Task.Delay(100);
        Assert.True(File.Exists(pidFile), "the spawned child never wrote its PID file");

        int childPid = int.Parse((await File.ReadAllTextAsync(pidFile)).Trim());
        // Poll briefly: process teardown after Kill(entireProcessTree) is not instant.
        bool childAlive = true;
        DateTime killDeadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < killDeadline)
        {
            try
            {
                using var p = Process.GetProcessById(childPid);
                if (p.HasExited) { childAlive = false; break; }
            }
            catch (ArgumentException)
            {
                childAlive = false; // PID gone entirely
                break;
            }
            await Task.Delay(100);
        }
        Assert.False(childAlive, $"child PID {childPid} survived the tree-kill");
    }

    // ---- L3: TrimLogBuffer (pure, internal) ----

    [Fact]
    public void TrimLogBuffer_UnderCap_Unchanged()
    {
        var sb = new StringBuilder();
        sb.AppendLine("small buffer");
        var before = sb.ToString();
        RoboCopyRunner.TrimLogBuffer(sb);
        Assert.Equal(before, sb.ToString());
    }

    [Fact]
    public void TrimLogBuffer_OverCap_KeepsTailOnLineBoundary()
    {
        var sb = new StringBuilder();
        var lineCount = 0;
        while (sb.Length <= RoboCopyRunner.MaxLogBufferChars + 500)
            sb.AppendLine($"line {lineCount++}");

        var lastLine = $"line {lineCount - 1}";
        RoboCopyRunner.TrimLogBuffer(sb);

        // Trimmed to roughly half the cap, never above it.
        Assert.True(sb.Length < RoboCopyRunner.MaxLogBufferChars);
        Assert.True(sb.Length > RoboCopyRunner.MaxLogBufferChars / 4);

        var text = sb.ToString();
        // The tail survives (LogParser only needs the trailing summary rows).
        Assert.EndsWith(lastLine, text.TrimEnd());
        // No partial line at the head: every retained segment is a whole "line N" row.
        foreach (var seg in text.Split('\n'))
        {
            var s = seg.TrimEnd('\r');
            if (s.Length == 0) continue;
            Assert.Matches(@"^line \d+$", s);
        }
    }

    [Fact]
    public void TrimLogBuffer_NoNewlineInTail_DropsRawChars()
    {
        // Single giant line with no '\n' anywhere: the newline<0 branch drops keepFrom
        // chars instead of waiting for a line boundary that never comes.
        var sb = new StringBuilder(new string('x', RoboCopyRunner.MaxLogBufferChars + 100));
        RoboCopyRunner.TrimLogBuffer(sb);
        Assert.Equal(RoboCopyRunner.MaxLogBufferChars / 2, sb.Length);
    }

    [Fact]
    public void TrimLogBuffer_HugeLine_BoundedSearch_KeepsAtLeastQuarterCap()
    {
        // M9/(24): one uninterrupted line spanning the whole retained window puts its
        // terminating newline beyond the CAP/4 search bound. The huge line starts
        // BEFORE keepFrom and runs past the bound, so the bounded search finds no
        // newline and drops exactly keepFrom chars (CAP/2 survives). The pre-M9
        // unbounded search would instead find the late newline and keep only ~6 chars,
        // so Assert.Equal(CAP/2) fails loudly against the old shape.
        var sb = new StringBuilder();
        sb.AppendLine(new string('x', RoboCopyRunner.MaxLogBufferChars)); // no internal newline
        sb.AppendLine("tail");

        RoboCopyRunner.TrimLogBuffer(sb);

        Assert.Equal(RoboCopyRunner.MaxLogBufferChars / 2, sb.Length);
        Assert.EndsWith("tail", sb.ToString().TrimEnd());
    }

    [Fact]
    public void TrimLogBuffer_Idempotent_UnderCapAfterFirstTrim()
    {
        var sb = new StringBuilder();
        while (sb.Length <= RoboCopyRunner.MaxLogBufferChars)
            sb.AppendLine("padding line to push over the cap");
        RoboCopyRunner.TrimLogBuffer(sb);
        var after = sb.Length;
        RoboCopyRunner.TrimLogBuffer(sb);
        Assert.Equal(after, sb.Length); // second call is a no-op (already under cap)
    }
}
