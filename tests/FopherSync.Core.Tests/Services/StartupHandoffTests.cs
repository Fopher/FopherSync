using FopherSync.Core.Services;
using Xunit;

namespace FopherSync.Core.Tests;

/// <summary>
/// M7 (finding M5-b): the elevation-restart mutex retry policy. The sleeper is injected so
/// these tests never really wait; production uses 31 attempts x 500ms ~= 15s.
/// </summary>
public class StartupHandoffTests
{
    [Fact]
    public async Task AcquireWithRetryAsync_ReturnsImmediately_OnFirstSuccess()
    {
        int calls = 0;
        int delays = 0;
        var ok = await StartupHandoff.AcquireWithRetryAsync(
            () => { calls++; return true; },
            delayAsync: _ => { delays++; return Task.CompletedTask; });

        Assert.True(ok);
        Assert.Equal(1, calls);
        Assert.Equal(0, delays);
    }

    [Fact]
    public async Task AcquireWithRetryAsync_Retries_UntilSuccess()
    {
        int calls = 0;
        var ok = await StartupHandoff.AcquireWithRetryAsync(
            () => { calls++; return calls >= 4; },
            delayAsync: _ => Task.CompletedTask);

        Assert.True(ok);
        Assert.Equal(4, calls);
    }

    [Fact]
    public async Task AcquireWithRetryAsync_ExhaustsBudget_WhenLockNeverReleased()
    {
        int calls = 0;
        int delays = 0;
        var ok = await StartupHandoff.AcquireWithRetryAsync(
            () => { calls++; return false; },
            attempts: StartupHandoff.RestartRetryAttempts,
            delayMs: StartupHandoff.RestartRetryDelayMs,
            delayAsync: ms =>
            {
                delays++;
                Assert.Equal(StartupHandoff.RestartRetryDelayMs, ms);
                return Task.CompletedTask;
            });

        Assert.False(ok);
        Assert.Equal(StartupHandoff.RestartRetryAttempts, calls);
        Assert.Equal(StartupHandoff.RestartRetryAttempts - 1, delays); // no delay before the first attempt
    }

    [Fact]
    public async Task AcquireWithRetryAsync_SingleAttempt_NeverDelays()
    {
        // Normal (non-restart) launches keep the instant signal-and-exit behavior.
        int calls = 0;
        int delays = 0;
        var ok = await StartupHandoff.AcquireWithRetryAsync(
            () => { calls++; return false; },
            attempts: 1,
            delayAsync: _ => { delays++; return Task.CompletedTask; });

        Assert.False(ok);
        Assert.Equal(1, calls);
        Assert.Equal(0, delays);
    }

    [Fact]
    public void RestartBudget_IsAboutFifteenSeconds()
    {
        // 31 attempts with 500ms between them (the first attempt is immediate) = 15s of delay budget.
        Assert.Equal(15000, (StartupHandoff.RestartRetryAttempts - 1) * StartupHandoff.RestartRetryDelayMs);
    }
}
