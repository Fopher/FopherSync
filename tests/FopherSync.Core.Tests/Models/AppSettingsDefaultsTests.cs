using FopherSync.Core.Models;

namespace FopherSync.Core.Tests;

// Pins the model-level defaults that M3 decisions depend on:
// H3 - the ntfy topic must NOT default to a guessable public name ("FopherSync");
//      users pick their own private topic (empty default).
// M1 invariant (regression guard) - archive retention defaults stay 0.
public class AppSettingsDefaultsTests
{
    [Fact]
    public void NtfyTopic_DefaultIsEmpty_NotGuessablePublicName()
    {
        var settings = new AppSettings();

        Assert.Equal("", settings.Notifications.NtfyTopic);
    }

    [Fact]
    public void DiscordWebhookUrl_DefaultIsEmpty()
    {
        var settings = new AppSettings();

        Assert.Equal("", settings.Notifications.DiscordWebhookUrl);
    }

    [Fact]
    public void DefaultArchiveRetentionCount_DefaultIsZero()
    {
        var settings = new AppSettings();

        // M1 decision: defaults stay 0; retention/iterations are opt-in.
        Assert.Equal(0, settings.DefaultArchiveRetentionCount);
    }

    [Fact]
    public void NotificationChannels_DefaultToDisabled()
    {
        var settings = new AppSettings();

        // Opt-in notification channels: nothing is sent until the user enables a channel.
        Assert.False(settings.Notifications.NtfyEnabled);
        Assert.False(settings.Notifications.DiscordEnabled);
        Assert.False(settings.Notifications.SmtpEnabled);
    }
}