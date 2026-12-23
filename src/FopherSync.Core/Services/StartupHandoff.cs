namespace FopherSync.Core.Services;

/// <summary>
/// M7 (finding M5-b): single-instance acquisition retry policy for the elevation-restart
/// handoff. The elevated instance retries mutex acquisition for a bounded window so an old
/// instance that is still closing cannot leave the user with a dead app (the pre-M7
/// one-shot wait + immediate self-Shutdown did exactly that).
/// </summary>
public static class StartupHandoff
{
    /// <summary>
    /// Attempt budget for an elevation restart: 31 attempts with 500ms between them
    /// (the first attempt is immediate) ~= 15 seconds total, per the ledger decision.
    /// </summary>
    public const int RestartRetryAttempts = 31;
    public const int RestartRetryDelayMs = 500;

    /// <summary>
    /// Calls tryAcquire until it returns true or the attempt budget is exhausted.
    /// Returns true as soon as acquisition succeeds; false means the lock is still held
    /// after the full window. The sleeper is injectable so tests never really wait.
    /// </summary>
    public static async Task<bool> AcquireWithRetryAsync(
        Func<bool> tryAcquire,
        int attempts = RestartRetryAttempts,
        int delayMs = RestartRetryDelayMs,
        Func<int, Task>? delayAsync = null)
    {
        delayAsync ??= ms => Task.Delay(ms);

        for (int attempt = 0; attempt < attempts; attempt++)
        {
            if (attempt > 0) await delayAsync(delayMs);
            if (tryAcquire()) return true;
        }
        return false;
    }
}
