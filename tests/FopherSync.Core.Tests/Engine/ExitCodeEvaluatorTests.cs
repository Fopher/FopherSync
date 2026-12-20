using FopherSync.Core.Engine;
using FopherSync.Core.Models;

namespace FopherSync.Core.Tests;

// Pure-logic tests for robocopy exit-code classification.
// AGENTS.md invariant: exit codes 0-7 are success/warning and 8+ is fatal; the code
// must never treat "anything other than 0" as failure.
public class ExitCodeEvaluatorTests
{
    [Theory]
    [InlineData(0, JobStatus.Success)]
    [InlineData(1, JobStatus.Success)]
    [InlineData(2, JobStatus.Success)]
    [InlineData(3, JobStatus.Success)]
    [InlineData(4, JobStatus.Warning)]
    [InlineData(5, JobStatus.Warning)]
    [InlineData(6, JobStatus.Warning)]
    [InlineData(7, JobStatus.Warning)]
    [InlineData(8, JobStatus.Failed)]
    [InlineData(9, JobStatus.Failed)]
    [InlineData(15, JobStatus.Failed)]
    [InlineData(16, JobStatus.Failed)]
    [InlineData(17, JobStatus.Failed)]
    [InlineData(100, JobStatus.Failed)]
    public void Evaluate_MapsExitCodeToStatus(int exitCode, JobStatus expected)
    {
        var (status, _) = ExitCodeEvaluator.Evaluate(exitCode);
        Assert.Equal(expected, status);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    public void Evaluate_CodesBelowEight_AreNeverFailed(int exitCode)
    {
        var (status, _) = ExitCodeEvaluator.Evaluate(exitCode);
        Assert.NotEqual(JobStatus.Failed, status);
    }

    [Theory]
    [InlineData(8)]
    [InlineData(16)]
    [InlineData(64)]
    public void Evaluate_CodesAtOrAboveEight_AreAlwaysFailed(int exitCode)
    {
        var (status, summary) = ExitCodeEvaluator.Evaluate(exitCode);
        Assert.Equal(JobStatus.Failed, status);
        Assert.Contains($"Code {exitCode}", summary);
    }

    [Fact]
    public void Evaluate_FatalRange_UsesFatalErrorWording()
    {
        var (_, summary) = ExitCodeEvaluator.Evaluate(16);
        Assert.Contains("Fatal Error", summary);
    }

    [Fact]
    public void Evaluate_PartialFailureRange_UsesPartialFailureWording()
    {
        var (_, summary) = ExitCodeEvaluator.Evaluate(8);
        Assert.Contains("Partial Failure", summary);
    }

    [Fact]
    public void Evaluate_SuccessCodes_ReportSuccess()
    {
        var (_, s0) = ExitCodeEvaluator.Evaluate(0);
        var (_, s1) = ExitCodeEvaluator.Evaluate(1);
        Assert.Contains("Success", s0);
        Assert.Contains("Success", s1);
    }
}
