using FopherSync.Core.Models;
using FopherSync.Core.Services;
using Xunit;

namespace FopherSync.Core.Tests;

/// <summary>
/// M7: quiet-hours window logic (pre-existing, previously untested; M7's headless sleep gate
/// now depends on it) and the residual-(26) headless sleep predicate.
/// NOTE: PowerService.Sleep itself is NEVER called in tests - it P/Invokes SetSuspendState and
/// would really suspend the machine. The forceCritical:false flip (finding L5) is verified by
/// code review only.
/// </summary>
public class PowerServiceTests
{
    private static AppSettings SettingsWithWindow(TimeSpan start, TimeSpan end, bool enabled = true) => new()
    {
        PreventSleepBetweenHours = enabled,
        TimeZoneId = "UTC", // fixed offset: checkTime-based assertions are deterministic
        PreventSleepStart = start,
        PreventSleepEnd = end,
    };

    [Fact]
    public void IsWithinPreventSleepHours_DaytimeWindow_InAndOut()
    {
        var settings = SettingsWithWindow(new TimeSpan(8, 0, 0), new TimeSpan(18, 0, 0));

        Assert.True(PowerService.IsWithinPreventSleepHours(settings, new DateTime(2026, 12, 23, 10, 0, 0, DateTimeKind.Utc)));
        Assert.False(PowerService.IsWithinPreventSleepHours(settings, new DateTime(2026, 12, 23, 20, 0, 0, DateTimeKind.Utc)));
        // Boundaries: start inclusive, end exclusive.
        Assert.True(PowerService.IsWithinPreventSleepHours(settings, new DateTime(2026, 12, 23, 8, 0, 0, DateTimeKind.Utc)));
        Assert.False(PowerService.IsWithinPreventSleepHours(settings, new DateTime(2026, 12, 23, 18, 0, 0, DateTimeKind.Utc)));
    }

    [Fact]
    public void IsWithinPreventSleepHours_OvernightWindow_SpanningMidnight()
    {
        var settings = SettingsWithWindow(new TimeSpan(22, 0, 0), new TimeSpan(6, 0, 0));

        Assert.True(PowerService.IsWithinPreventSleepHours(settings, new DateTime(2026, 12, 23, 23, 30, 0, DateTimeKind.Utc)));
        Assert.True(PowerService.IsWithinPreventSleepHours(settings, new DateTime(2026, 12, 23, 5, 0, 0, DateTimeKind.Utc)));
        Assert.False(PowerService.IsWithinPreventSleepHours(settings, new DateTime(2026, 12, 23, 12, 0, 0, DateTimeKind.Utc)));
    }

    [Fact]
    public void IsWithinPreventSleepHours_EqualStartEnd_BlocksAllDay()
    {
        var settings = SettingsWithWindow(new TimeSpan(8, 0, 0), new TimeSpan(8, 0, 0));
        Assert.True(PowerService.IsWithinPreventSleepHours(settings, new DateTime(2026, 12, 23, 3, 0, 0, DateTimeKind.Utc)));
    }

    [Fact]
    public void IsWithinPreventSleepHours_Disabled_NeverBlocks()
    {
        var settings = SettingsWithWindow(new TimeSpan(8, 0, 0), new TimeSpan(18, 0, 0), enabled: false);
        Assert.False(PowerService.IsWithinPreventSleepHours(settings, new DateTime(2026, 12, 23, 10, 0, 0, DateTimeKind.Utc)));
    }

    [Fact]
    public void ShouldRequestHeadlessSleep_SingleGate()
    {
        // M7 residual (26): the headless gate = SleepAfterComplete AND outside quiet hours.
        var settings = SettingsWithWindow(new TimeSpan(0, 0, 0), new TimeSpan(0, 0, 0)); // equal start/end = all day blocked
        settings.SleepAfterComplete = true;

        Assert.False(PowerService.ShouldRequestHeadlessSleep(settings)); // within quiet hours -> no sleep request

        settings.PreventSleepBetweenHours = false;
        Assert.True(PowerService.ShouldRequestHeadlessSleep(settings)); // outside quiet hours -> sleep request

        settings.SleepAfterComplete = false;
        Assert.False(PowerService.ShouldRequestHeadlessSleep(settings)); // feature disabled -> no sleep request

        Assert.False(PowerService.ShouldRequestHeadlessSleep(null!)); // null-safe
    }
}
