using FopherSync.Core.Models;

namespace FopherSync.Notifications;

/// <summary>
/// M3 (AGENTS.md section 3): channels are dispatched in PARALLEL with a per-channel
/// timeout, so one slow channel (e.g. a hung SMTP relay) can never stall backup
/// completion or headless shutdown indefinitely. Per-channel results are aggregated
/// and returned; callers surface failures (never recursively notify about them).
/// </summary>
public class NotificationDispatcher
{
    /// <summary>M3: per-channel send timeout. A channel that has not finished in this window is abandoned.</summary>
    public const int DefaultPerChannelTimeoutSeconds = 30;

    private readonly NotificationSettings _settings;
    private readonly List<INotifier> _notifiers = new();
    private readonly int _perChannelTimeoutSeconds;

    public NotificationDispatcher(
        NotificationSettings settings,
        HttpClient? httpClient = null,
        int? perChannelTimeoutSeconds = null,
        IEnumerable<INotifier>? notifiers = null)
    {
        _settings = settings;

        if (notifiers != null)
        {
            // Test seam: injected channels are dispatched as-is (no enabled-filtering).
            _notifiers.AddRange(notifiers);
        }
        else
        {
            // M3: only ENABLED channels are dispatched. Disabled channels used to report a
            // (false, "...disabled...") row that callers could mistake for a failure; an
            // off channel is not a failure, so it produces no result row at all.
            if (settings.NtfyEnabled) _notifiers.Add(new NtfyNotifier(settings, httpClient));
            if (settings.DiscordEnabled) _notifiers.Add(new DiscordNotifier(settings, httpClient));
            if (settings.SmtpEnabled) _notifiers.Add(new SmtpNotifier(settings));
        }

        _perChannelTimeoutSeconds = perChannelTimeoutSeconds ?? DefaultPerChannelTimeoutSeconds;
    }

    public async Task<List<(string Channel, bool Success, string Message)>> DispatchAsync(
        JobRunRecord record,
        CancellationToken cancellationToken = default)
    {
        var results = new List<(string, bool, string)>();

        // Check if we should notify for this status
        var shouldNotify = record.Status switch
        {
            JobStatus.Success => _settings.NotifyOnSuccess,
            JobStatus.Warning => _settings.NotifyOnWarning,
            JobStatus.Failed => _settings.NotifyOnFailure,
            JobStatus.AbortedBySafetyGuard => _settings.NotifyOnFailure,
            _ => false
        };

        if (!shouldNotify) return results;

        var payload = NotificationPayload.FromRecord(record);

        // M3: parallel dispatch. WhenAll never faults here because every task is wrapped
        // by RunChannelAsync, which converts every outcome (including cancellation and
        // thrown exceptions) into a result tuple.
        var sends = _notifiers
            .Select(n => RunChannelAsync(n, payload, cancellationToken))
            .ToList();
        var outcomes = await Task.WhenAll(sends);

        for (int i = 0; i < _notifiers.Count; i++)
            results.Add((_notifiers[i].ChannelName, outcomes[i].Success, outcomes[i].Message));

        return results;
    }

    /// <summary>
    /// M3: runs one channel under the per-channel timeout. The notifier also receives a
    /// linked cancellation token (channels that honor it abort early); the Task.Delay is
    /// the backstop for channels that do not. An abandoned send is observed but its
    /// result is discarded - the timeout row is what the caller sees.
    /// </summary>
    private async Task<(bool Success, string Message)> RunChannelAsync(
        INotifier notifier,
        NotificationPayload payload,
        CancellationToken callerToken)
    {
        try
        {
            using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(_perChannelTimeoutSeconds));
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(callerToken, timeoutCts.Token);

            var send = notifier.SendNotificationAsync(payload, linked.Token);
            var finished = await Task.WhenAny(send, Task.Delay(TimeSpan.FromSeconds(_perChannelTimeoutSeconds), CancellationToken.None));

            if (!ReferenceEquals(finished, send))
            {
                // Timed out: observe any later fault so it cannot surface as an
                // unobserved-task exception, then report the timeout.
                _ = send.ContinueWith(t => { _ = t.Exception; }, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
                return (false, $"timed out after {_perChannelTimeoutSeconds} seconds and was abandoned");
            }

            return await send;
        }
        catch (OperationCanceledException)
        {
            // Distinguish caller cancellation from the per-channel timeout winning the race.
            return callerToken.IsCancellationRequested
                ? (false, "cancelled")
                : (false, $"timed out after {_perChannelTimeoutSeconds} seconds and was abandoned");
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }
}
