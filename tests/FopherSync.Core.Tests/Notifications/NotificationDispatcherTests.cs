using System.Diagnostics;
using FopherSync.Core.Models;
using FopherSync.Notifications;
using Xunit;

namespace FopherSync.Core.Tests.Notifications;

/// <summary>
/// M3: parallel dispatch, per-channel timeout, aggregated results, status gating.
/// Uses injected fake notifiers so no network I/O ever happens in these tests.
/// </summary>
public class NotificationDispatcherTests
{
    private sealed class FakeNotifier : INotifier
    {
        private readonly Func<CancellationToken, Task<(bool Success, string Message)>> _send;

        public FakeNotifier(string channelName, Func<CancellationToken, Task<(bool Success, string Message)>> send)
        {
            ChannelName = channelName;
            _send = send;
        }

        public string ChannelName { get; }

        public Task<(bool Success, string Message)> SendNotificationAsync(NotificationPayload payload, CancellationToken cancellationToken = default)
            => _send(cancellationToken);

        public Task<(bool Success, string Message)> SendTestNotificationAsync(CancellationToken cancellationToken = default)
            => _send(cancellationToken);
    }

    private static JobRunRecord MakeRecord(JobStatus status) => new()
    {
        Id = 1,
        JobId = "job-test",
        JobName = "Test Job",
        StartTime = DateTime.UtcNow.AddMinutes(-1),
        EndTime = DateTime.UtcNow,
        DurationSeconds = 30,
        Status = status,
        ExitCode = 0,
        ExitSummary = "Done",
    };

    private static NotificationSettings DefaultSettings() => new()
    {
        NotifyOnSuccess = true,
        NotifyOnWarning = true,
        NotifyOnFailure = true,
    };

    [Fact]
    public async Task DispatchAsync_RunsChannelsInParallel()
    {
        // Two channels each taking ~1s: sequential would take 2s+, parallel stays near 1s.
        var slowOk = new FakeNotifier("slow", async ct =>
        {
            await Task.Delay(1000, ct);
            return (true, "ok");
        });
        var fastOk = new FakeNotifier("fast", async ct =>
        {
            await Task.Delay(1000, ct);
            return (true, "ok");
        });

        var dispatcher = new NotificationDispatcher(DefaultSettings(), notifiers: new[] { slowOk, fastOk }, perChannelTimeoutSeconds: 10);
        var sw = Stopwatch.StartNew();
        var results = await dispatcher.DispatchAsync(MakeRecord(JobStatus.Success));
        sw.Stop();

        Assert.Equal(2, results.Count);
        Assert.All(results, r => Assert.True(r.Success));
        Assert.True(sw.ElapsedMilliseconds < 1900,
            $"Parallel dispatch should finish near 1s, took {sw.ElapsedMilliseconds}ms (sequential would be 2000ms+).");
    }

    [Fact]
    public async Task DispatchAsync_TimesOutChannelThatIgnoresCancellationToken()
    {
        // Backstop path: the notifier ignores the linked token, so the Task.Delay backstop
        // must abandon it and report a timeout row while the healthy channel still succeeds.
        var zombie = new FakeNotifier("zombie", _ => Task.Delay(5000).ContinueWith(_ => (true, "zombie finished")));
        var healthy = new FakeNotifier("healthy", _ => Task.FromResult((true, "ok")));

        var dispatcher = new NotificationDispatcher(DefaultSettings(), notifiers: new INotifier[] { zombie, healthy }, perChannelTimeoutSeconds: 1);
        var sw = Stopwatch.StartNew();
        var results = await dispatcher.DispatchAsync(MakeRecord(JobStatus.Success));
        sw.Stop();

        Assert.Equal(2, results.Count);
        var zombieRow = results.Single(r => r.Channel == "zombie");
        var healthyRow = results.Single(r => r.Channel == "healthy");
        Assert.False(zombieRow.Success);
        Assert.Contains("timed out", zombieRow.Message, StringComparison.OrdinalIgnoreCase);
        Assert.True(healthyRow.Success);
        Assert.True(sw.ElapsedMilliseconds < 3000,
            $"Dispatch should return near the 1s timeout, took {sw.ElapsedMilliseconds}ms.");
    }

    [Fact]
    public async Task DispatchAsync_TimesOutChannelThatHonorsCancellationToken()
    {
        // Race path: the notifier honors the linked token, so the send faults with OCE at
        // the timeout moment; the dispatcher must still report a timeout row.
        var slow = new FakeNotifier("slow", ct => Task.Delay(5000, ct).ContinueWith(_ => (true, "ok")));
        var dispatcher = new NotificationDispatcher(DefaultSettings(), notifiers: new[] { slow }, perChannelTimeoutSeconds: 1);

        var results = await dispatcher.DispatchAsync(MakeRecord(JobStatus.Success));

        var row = Assert.Single(results);
        Assert.Equal("slow", row.Channel);
        Assert.False(row.Success);
        Assert.Contains("timed out", row.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task DispatchAsync_PreservesChannelOrder()
    {
        var a = new FakeNotifier("alpha", _ => Task.FromResult((true, "a")));
        var b = new FakeNotifier("beta", _ => Task.FromResult((true, "b")));

        var dispatcher = new NotificationDispatcher(DefaultSettings(), notifiers: new INotifier[] { a, b });
        var results = await dispatcher.DispatchAsync(MakeRecord(JobStatus.Success));

        Assert.Equal(new[] { "alpha", "beta" }, results.Select(r => r.Channel).ToArray());
    }

    [Fact]
    public async Task DispatchAsync_FailurePropagatesChannelMessage()
    {
        var failing = new FakeNotifier("bad", _ => Task.FromResult((false, "smtp exploded")));
        var dispatcher = new NotificationDispatcher(DefaultSettings(), notifiers: new[] { failing });

        var results = await dispatcher.DispatchAsync(MakeRecord(JobStatus.Failed));

        var row = Assert.Single(results);
        Assert.False(row.Success);
        Assert.Equal("smtp exploded", row.Message);
    }

    [Fact]
    public async Task DispatchAsync_ThrowsBecomeFailureRows()
    {
        var thrower = new FakeNotifier("thrower", _ => throw new InvalidOperationException("boom"));
        var dispatcher = new NotificationDispatcher(DefaultSettings(), notifiers: new[] { thrower });

        var results = await dispatcher.DispatchAsync(MakeRecord(JobStatus.Success));

        var row = Assert.Single(results);
        Assert.False(row.Success);
        Assert.Contains("boom", row.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DispatchAsync_PreCancelledTokenYieldsCancelledRow()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        var cooperative = new FakeNotifier("coop", ct =>
            ct.IsCancellationRequested
                ? Task.FromException<(bool, string)>(new OperationCanceledException(ct))
                : Task.FromResult((true, "ok")));

        var dispatcher = new NotificationDispatcher(DefaultSettings(), notifiers: new[] { cooperative });
        var results = await dispatcher.DispatchAsync(MakeRecord(JobStatus.Success), cts.Token);

        var row = Assert.Single(results);
        Assert.False(row.Success);
        Assert.Equal("cancelled", row.Message);
    }

    [Fact]
    public async Task DispatchAsync_StatusGatingSuppressesWhenFlagOff()
    {
        var ok = new FakeNotifier("ch", _ => Task.FromResult((true, "ok")));
        var settings = DefaultSettings();
        settings.NotifyOnSuccess = false;

        var dispatcher = new NotificationDispatcher(settings, notifiers: new[] { ok });
        var results = await dispatcher.DispatchAsync(MakeRecord(JobStatus.Success));

        Assert.Empty(results);
    }

    [Fact]
    public async Task DispatchAsync_AbortedBySafetyGuardUsesFailureGate()
    {
        var ok = new FakeNotifier("ch", _ => Task.FromResult((true, "ok")));
        var settings = DefaultSettings();
        settings.NotifyOnFailure = false;

        var dispatcher = new NotificationDispatcher(settings, notifiers: new[] { ok });
        var results = await dispatcher.DispatchAsync(MakeRecord(JobStatus.AbortedBySafetyGuard));

        Assert.Empty(results);
    }

    [Fact]
    public async Task DispatchAsync_DisabledChannelsProduceNoRows()
    {
        // All channels disabled by default in NotificationSettings: an off channel is not a
        // failure, so dispatch must yield zero rows rather than "(false, ...disabled...)" rows.
        var dispatcher = new NotificationDispatcher(new NotificationSettings());
        var results = await dispatcher.DispatchAsync(MakeRecord(JobStatus.Success));

        Assert.Empty(results);
    }
}
