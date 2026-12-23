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
        // Dry run: robocopy /L cannot damage anything; the point is the post-script gate
        // (backup already succeeded, so a post-script problem must never fail the job).
        var record = await runner.RunJobAsync(job, logDir, isDryRun: true, cancellationToken: default, defaultRetention: 5);

        Assert.NotEqual(JobStatus.Failed, record.Status);
        Assert.Contains("Post-backup script", record.ExitSummary);
        Assert.Contains("non-zero exit code", record.ExitSummary);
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
