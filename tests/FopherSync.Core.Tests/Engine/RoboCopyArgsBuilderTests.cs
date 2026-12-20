using FopherSync.Core.Engine;
using FopherSync.Core.Models;

namespace FopherSync.Core.Tests;

// Pure-logic tests for RoboCopyArgsBuilder: flag composition, CLI quoting, and clamping.
// AGENTS.md invariant: default (Incremental) flags are strictly /E /XO. Exit-code
// classification lives in ExitCodeEvaluator (see ExitCodeEvaluatorTests).
public class RoboCopyArgsBuilderTests
{
    private const string Q = "\""; // the double-quote character emitted by the CLI quoter

    private static BackupJob NewJob(string src = @"C:\Src", string dst = @"D:\Dest", BackupMode mode = BackupMode.Incremental)
    {
        return new BackupJob
        {
            SourcePath = src,
            DestinationPath = dst,
            Mode = mode,
        };
    }

    [Fact]
    public void FormatPathForCli_BareDriveLetter_ReturnsDriveRootWithDot()
    {
        // "C:" and "C:\" both denote the C: root; robocopy needs "C:\." to avoid the
        // trailing-backslash escaped-quote bug and to name the true root.
        Assert.Equal(Q + @"C:\." + Q, RoboCopyArgsBuilder.FormatPathForCli("C:"));
        Assert.Equal(Q + @"C:\." + Q, RoboCopyArgsBuilder.FormatPathForCli(@"C:\"));
        Assert.Equal(Q + @"E:\." + Q, RoboCopyArgsBuilder.FormatPathForCli(@"E:\"));
    }

    [Fact]
    public void FormatPathForCli_NormalPath_QuotesAndStripsTrailingSeparators()
    {
        Assert.Equal(Q + @"C:\Users\me" + Q, RoboCopyArgsBuilder.FormatPathForCli(@"C:\Users\me"));
        Assert.Equal(Q + @"C:\Users\me" + Q, RoboCopyArgsBuilder.FormatPathForCli(@"C:\Users\me\"));
        Assert.Equal(Q + @"C:\Users\me" + Q, RoboCopyArgsBuilder.FormatPathForCli(@"C:\Users\me\\"));
        Assert.Equal(Q + @"C:\Users\me" + Q, RoboCopyArgsBuilder.FormatPathForCli(@"C:\Users\me/"));
    }

    [Fact]
    public void FormatPathForCli_PathWithSpaces_StaysQuoted()
    {
        Assert.Equal(Q + @"C:\Program Files\App" + Q, RoboCopyArgsBuilder.FormatPathForCli(@"C:\Program Files\App"));
    }

    [Fact]
    public void BuildArguments_Incremental_UsesExactlyEandXo()
    {
        var args = RoboCopyArgsBuilder.BuildArguments(NewJob());
        Assert.Contains("/E /XO", args);
        Assert.DoesNotContain("/MIR", args);
        Assert.DoesNotContain("/MOVE", args);
        Assert.DoesNotContain("/PURGE", args);
    }

    [Fact]
    public void BuildArguments_Mirror_UsesMir()
    {
        var args = RoboCopyArgsBuilder.BuildArguments(NewJob(mode: BackupMode.Mirror));
        Assert.Contains("/MIR", args);
        Assert.DoesNotContain("/XO", args);
        Assert.DoesNotContain("/MOVE", args);
    }

    [Fact]
    public void BuildArguments_Move_UsesEandMove()
    {
        var args = RoboCopyArgsBuilder.BuildArguments(NewJob(mode: BackupMode.Move));
        Assert.Contains("/MOVE", args);
        Assert.DoesNotContain("/MIR", args);
        Assert.DoesNotContain("/XO", args);
    }

    [Fact]
    public void BuildArguments_LeadsWithQuotedSourceDestAndWildcard()
    {
        var args = RoboCopyArgsBuilder.BuildArguments(NewJob(@"C:\Src", @"D:\Dest"));
        var prefix = Q + @"C:\Src" + Q + " " + Q + @"D:\Dest" + Q + " " + "*.*" + " ";
        Assert.StartsWith(prefix, args);
    }

    [Fact]
    public void BuildArguments_PreserveSecurity_AddsBackupAndSecFixFlags()
    {
        var job = NewJob();
        job.PreserveSecurityPermissions = true;
        Assert.Contains("/B /COPY:DATS /SECFIX", RoboCopyArgsBuilder.BuildArguments(job));

        var plain = NewJob(); // PreserveSecurityPermissions defaults to false
        Assert.DoesNotContain("/SECFIX", RoboCopyArgsBuilder.BuildArguments(plain));
    }

    [Theory]
    [InlineData(100, 10)]
    [InlineData(-5, 0)]
    [InlineData(2, 2)]
    public void BuildArguments_ClampsRetryCount(int input, int expected)
    {
        var job = NewJob();
        job.RetryCount = input;
        Assert.Contains($"/R:{expected} ", RoboCopyArgsBuilder.BuildArguments(job));
    }

    [Theory]
    [InlineData(100, 60)]
    [InlineData(-1, 0)]
    [InlineData(5, 5)]
    public void BuildArguments_ClampsRetryWaitSeconds(int input, int expected)
    {
        var job = NewJob();
        job.RetryWaitSeconds = input;
        Assert.Contains($"/W:{expected} ", RoboCopyArgsBuilder.BuildArguments(job));
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(200, 64)]
    [InlineData(8, 8)]
    public void BuildArguments_ClampsThreadCount(int input, int expected)
    {
        var job = NewJob();
        job.ThreadCount = input;
        Assert.Contains($"/MT:{expected} ", RoboCopyArgsBuilder.BuildArguments(job));
    }

    [Fact]
    public void BuildArguments_UsesModelDefaultsForRetryAndThreads()
    {
        var args = RoboCopyArgsBuilder.BuildArguments(NewJob());
        Assert.Contains("/R:2 ", args);
        Assert.Contains("/W:5 ", args);
        Assert.Contains("/MT:8 ", args);
    }

    [Fact]
    public void BuildArguments_IncludesExcludeFilePatterns()
    {
        var args = RoboCopyArgsBuilder.BuildArguments(NewJob());
        Assert.Contains("/XF ", args);
        Assert.Contains("\"*.tmp\"", args);
        Assert.Contains("\"Thumbs.db\"", args);
        Assert.Contains("\"desktop.ini\"", args);
    }

    [Fact]
    public void BuildArguments_IncludesBuiltInAndCustomExcludeDirectories()
    {
        var args = RoboCopyArgsBuilder.BuildArguments(NewJob());
        Assert.Contains("/XD ", args);
        Assert.Contains("\"$RECYCLE.BIN\"", args);
        Assert.Contains("\"System Volume Information\"", args);
        Assert.Contains("\"Recovery\"", args);
        Assert.Contains("\"node_modules\"", args);
    }

    [Fact]
    public void BuildArguments_AlwaysEmitsOutputFormattingFlags()
    {
        var args = RoboCopyArgsBuilder.BuildArguments(NewJob());
        Assert.Contains("/V /TS /FP /NP /BYTES", args);
    }

    [Fact]
    public void BuildArguments_LogFile_AddsTeeAndLogPlus()
    {
        var args = RoboCopyArgsBuilder.BuildArguments(NewJob(), logFilePath: @"C:\Logs\job.log");
        Assert.Contains("/TEE", args);
        Assert.Contains("/LOG+:", args);
        Assert.Contains("\"C:\\Logs\\job.log\"", args);
    }

    [Fact]
    public void BuildArguments_DryRun_AddsListOnlyFlagLast()
    {
        var dry = RoboCopyArgsBuilder.BuildArguments(NewJob(), isDryRun: true);
        var live = RoboCopyArgsBuilder.BuildArguments(NewJob(), isDryRun: false);
        Assert.EndsWith("/L", dry);
        Assert.EndsWith("/BYTES", live); // no /L when not simulating
    }
}
