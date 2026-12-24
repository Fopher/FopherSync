using FopherSync.Core.Models;
using FopherSync.Notifications;
using MailKit.Security;
using Xunit;

namespace FopherSync.Core.Tests.Notifications;

/// <summary>
/// N1: strict TLS policy (StartTls / SslOnConnect, plaintext only behind explicit opt-in).
/// N2: HTML encoding of every payload field interpolated into the email body.
/// </summary>
public class SmtpNotifierSecurityTests
{
    [Theory]
    [InlineData(465, SecureSocketOptions.SslOnConnect)]
    [InlineData(587, SecureSocketOptions.StartTls)]
    [InlineData(25, SecureSocketOptions.StartTls)]
    [InlineData(2525, SecureSocketOptions.StartTls)]
    public void ResolveSecureSocketOptions_WithEncryptionOn_IsStrict(int port, SecureSocketOptions expected)
    {
        var settings = new NotificationSettings { SmtpUseSsl = true, SmtpPort = port };
        Assert.Equal(expected, SmtpNotifier.ResolveSecureSocketOptions(settings));
    }

    [Fact]
    public void ResolveSecureSocketOptions_EncryptionOff_RequiresExplicitOptIn()
    {
        var strict = new NotificationSettings { SmtpUseSsl = false, SmtpAllowInsecure = false };
        Assert.Null(SmtpNotifier.ResolveSecureSocketOptions(strict));

        var optIn = new NotificationSettings { SmtpUseSsl = false, SmtpAllowInsecure = true };
        Assert.Equal(SecureSocketOptions.None, SmtpNotifier.ResolveSecureSocketOptions(optIn));
    }

    [Fact]
    public async Task SendNotificationAsync_PlaintextWithoutOptIn_IsRejectedBeforeNetwork()
    {
        // The rejection must happen before any socket I/O: an unreachable host proves nothing
        // was contacted (the call returns instantly with the policy message).
        var notifier = new SmtpNotifier(new NotificationSettings
        {
            SmtpEnabled = true,
            SmtpHost = "smtp.unreachable.invalid",
            SmtpPort = 587,
            SmtpUseSsl = false,
            SmtpAllowInsecure = false,
            RecipientEmail = "someone@example.com",
        });

        var payload = new NotificationPayload
        {
            JobName = "Test Job",
            Status = JobStatus.Success,
            Summary = "Done",
            Timestamp = DateTime.UtcNow,
        };

        var (success, message) = await notifier.SendNotificationAsync(payload);

        Assert.False(success);
        Assert.Contains("security policy", message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task SendNotificationAsync_InvalidRecipientAddress_FriendlyFailureRow()
    {
        // M6 hardening (skeptic review): MailboxAddress.Parse used to throw outside the
        // send try/catch, crashing the GUI test-send path on a simple typo. The friendly
        // row must surface instead. TLS is on so address construction is reached.
        var notifier = new SmtpNotifier(new NotificationSettings
        {
            SmtpEnabled = true,
            SmtpHost = "smtp.example.invalid",
            SmtpPort = 587,
            SmtpUseSsl = true,
            RecipientEmail = "not a valid address",
        });

        var payload = new NotificationPayload
        {
            JobName = "Test Job",
            Status = JobStatus.Success,
            Summary = "Done",
            Timestamp = DateTime.UtcNow,
        };

        var (success, message) = await notifier.SendNotificationAsync(payload);

        Assert.False(success);
        Assert.Contains("SMTP address error", message, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildHtmlBody_EncodesAllPayloadFields()
    {
        var payload = new NotificationPayload
        {
            JobName = "<script>alert('xss')</script>",
            Status = JobStatus.Failed,
            Summary = "Tom & Jerry <b>bold</b>",
            Timestamp = new DateTime(2026, 12, 23, 2, 0, 0, DateTimeKind.Utc),
            ErrorCount = 2,
            ErrorDetails = "robocopy said \"access is denied\" & <fatal>",
        };

        var html = SmtpNotifier.BuildHtmlBody(payload);

        // Raw markup from payload fields must never survive into the body.
        Assert.DoesNotContain("<script>", html, StringComparison.Ordinal);
        Assert.DoesNotContain("<b>bold</b>", html, StringComparison.Ordinal);
        Assert.DoesNotContain("\"access is denied\"", html, StringComparison.Ordinal);

        // Encoded forms must be present.
        Assert.Contains("&lt;script&gt;", html, StringComparison.Ordinal);
        Assert.Contains("Tom &amp; Jerry", html, StringComparison.Ordinal);
        Assert.Contains("&lt;b&gt;bold&lt;/b&gt;", html, StringComparison.Ordinal);
        Assert.Contains("&quot;access is denied&quot;", html, StringComparison.Ordinal);
        Assert.Contains("&lt;fatal&gt;", html, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildHtmlBody_RendersStatusAndFormatting()
    {
        var payload = new NotificationPayload
        {
            JobName = "Backup",
            Status = JobStatus.Success,
            Summary = "All good",
            Timestamp = new DateTime(2026, 12, 23, 2, 0, 0, DateTimeKind.Utc),
            FilesCopied = 1234,
            BytesTransferred = 2048,
            ErrorCount = 0,
        };

        var html = SmtpNotifier.BuildHtmlBody(payload);

        Assert.Contains("FopherSync: SUCCESS", html, StringComparison.Ordinal);
        Assert.Contains("#388E3C", html, StringComparison.Ordinal); // success color
        Assert.Contains("2026-12-23 02:00:00", html, StringComparison.Ordinal); // explicit timestamp format
        Assert.Contains("KB", html, StringComparison.Ordinal); // FormatBytes output
    }

    [Fact]
    public void BuildHtmlBody_WarningAndFailureStatuses()
    {
        var warning = SmtpNotifier.BuildHtmlBody(new NotificationPayload
        {
            JobName = "J",
            Status = JobStatus.Warning,
            Summary = "S",
            Timestamp = DateTime.UtcNow,
        });
        Assert.Contains("FopherSync: WARNING", warning, StringComparison.Ordinal);
        Assert.Contains("#F57C00", warning, StringComparison.Ordinal);

        var failure = SmtpNotifier.BuildHtmlBody(new NotificationPayload
        {
            JobName = "J",
            Status = JobStatus.Failed,
            Summary = "S",
            Timestamp = DateTime.UtcNow,
        });
        Assert.Contains("FopherSync: FAILED", failure, StringComparison.Ordinal);
        Assert.Contains("#D32F2F", failure, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildSubject_StripsCRLF_CannotInjectHeaders()
    {
        // M9/(29): a hand-edited job name carrying CR/LF must not survive into the
        // subject (MIME header injection defense).
        var payload = new NotificationPayload
        {
            JobName = "Evil\r\nX-Mailer: injected",
            Status = JobStatus.Success,
            Summary = "Done",
            Timestamp = DateTime.UtcNow,
        };

        var subject = SmtpNotifier.BuildSubject(payload, "SUCCESS");

        Assert.DoesNotContain("\r", subject, StringComparison.Ordinal);
        Assert.DoesNotContain("\n", subject, StringComparison.Ordinal);
        Assert.StartsWith("[FopherSync] ", subject, StringComparison.Ordinal);
        Assert.EndsWith(" - SUCCESS", subject, StringComparison.Ordinal);
    }
}
