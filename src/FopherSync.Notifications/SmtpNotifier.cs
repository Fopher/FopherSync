using System.Net;
using MailKit.Net.Smtp;
using MailKit.Security;
using MimeKit;
using FopherSync.Core.Models;

namespace FopherSync.Notifications;

public class SmtpNotifier : INotifier
{
    /// <summary>
    /// M9/(27): const marker appended to the success message when a send went out
    /// WITHOUT TLS (the allow-insecure opt-in path). Callers that log notification
    /// results check for it and emit an audit line, so a successful-but-insecure
    /// send leaves a trace without a log sink being plumbed into the notifier.
    /// </summary>
    public const string InsecureSendMarker = "[INSECURE-SEND]";

    private readonly NotificationSettings _settings;

    public string ChannelName => "Email (SMTP)";

    public SmtpNotifier(NotificationSettings settings)
    {
        _settings = settings;
    }

    public async Task<(bool Success, string Message)> SendNotificationAsync(NotificationPayload payload, CancellationToken cancellationToken = default)
    {
        if (!_settings.SmtpEnabled ||
            string.IsNullOrWhiteSpace(_settings.SmtpHost) ||
            string.IsNullOrWhiteSpace(_settings.RecipientEmail))
        {
            return (false, "SMTP is disabled or recipient email is missing.");
        }

        // N1: resolve the TLS policy BEFORE any network I/O. A plaintext configuration is
        // rejected up front instead of silently downgrading and exposing credentials.
        var secureOption = ResolveSecureSocketOptions(_settings);
        if (secureOption is null)
        {
            return (false, "SMTP security policy rejected the send: 'Use TLS encryption' is off and the 'Allow insecure' opt-in is not enabled. Turn TLS on, or enable the opt-in only for a trusted local/LAN relay that genuinely cannot do TLS.");
        }

        var isFailure = payload.Status == JobStatus.Failed || payload.Status == JobStatus.AbortedBySafetyGuard;
        var isWarning = payload.Status == JobStatus.Warning;
        var statusWord = isFailure ? "FAILED" : (isWarning ? "WARNING" : "SUCCESS");

        var message = new MimeMessage();
        var sender = !string.IsNullOrWhiteSpace(_settings.SenderEmail) 
            ? _settings.SenderEmail 
            : (!string.IsNullOrWhiteSpace(_settings.SmtpUsername) ? _settings.SmtpUsername : "fophersync@local");

        // M6 skeptic review: address parsing can throw on malformed values or non-email
        // senders (local NAS relays often use bare usernames). Convert that into a friendly
        // failure row instead of an unhandled-exception crash on the GUI test-send path.
        try
        {
            message.From.Add(new MailboxAddress("FopherSync", sender));
            message.To.Add(MailboxAddress.Parse(_settings.RecipientEmail));
        }
        catch (Exception ex)
        {
            return (false, $"SMTP address error: the sender or recipient address is invalid. " +
                $"Use full email addresses (name@domain) in the recipient and username/sender fields. Details: {ex.Message}");
        }

        message.Subject = BuildSubject(payload, statusWord);

        var bodyBuilder = new BodyBuilder();

        // N2: the HTML body is built by BuildHtmlBody(), which HTML-encodes every payload
        // field interpolated into the markup (job name, summary, raw error details).
        var html = BuildHtmlBody(payload);

        bodyBuilder.HtmlBody = html;
        bodyBuilder.TextBody = $"FopherSync: {payload.JobName} - {statusWord}\n\nSummary: {payload.Summary}\nDuration: {payload.DurationSeconds:F1}s\nFiles Copied: {payload.FilesCopied}\nErrors: {payload.ErrorCount}";

        message.Body = bodyBuilder.ToMessageBody();

        try
        {
            using var client = new SmtpClient();

            // N1: secureOption was resolved (and policy-checked) before any network I/O;
            // strict StartTls/SslOnConnect here, never StartTlsWhenAvailable.
            await client.ConnectAsync(_settings.SmtpHost, _settings.SmtpPort, secureOption.Value, cancellationToken);

            if (!string.IsNullOrWhiteSpace(_settings.SmtpUsername) && !string.IsNullOrWhiteSpace(_settings.SmtpPassword))
            {
                await client.AuthenticateAsync(_settings.SmtpUsername, _settings.SmtpPassword, cancellationToken);
            }

            await client.SendAsync(message, cancellationToken);
            await client.DisconnectAsync(true, cancellationToken);

            // M9/(27): mark a successful-but-insecure send (TLS off behind the explicit
            // allow-insecure opt-in) so callers can log an audit line. See InsecureSendMarker.
            var insecureNote = secureOption == SecureSocketOptions.None ? $" {InsecureSendMarker}" : string.Empty;
            return (true, $"Email alert sent successfully.{insecureNote}");
        }
        catch (Exception ex)
        {
            return (false, $"SMTP send error: {ex.Message}");
        }
    }

    public async Task<(bool Success, string Message)> SendTestNotificationAsync(CancellationToken cancellationToken = default)
    {
        var testPayload = new NotificationPayload
        {
            JobName = "Test Email Verification",
            Status = JobStatus.Success,
            Summary = "Your SMTP email settings are correctly configured for FopherSync.",
            Timestamp = DateTime.UtcNow,
            DurationSeconds = 0.8,
            FilesCopied = 1,
            BytesTransferred = 2048,
            IsDryRun = true
        };

        return await SendNotificationAsync(testPayload, cancellationToken);
    }

    /// <summary>
    /// N1: resolves the TLS policy to a MailKit socket option. Returns null when the
    /// configuration would transmit credentials or content in plaintext, so the caller
    /// can reject the send instead of silently downgrading.
    /// </summary>
    internal static SecureSocketOptions? ResolveSecureSocketOptions(NotificationSettings settings)
    {
        if (settings.SmtpUseSsl)
        {
            // Encryption on: port 465 = implicit TLS on connect; every other port = strict
            // STARTTLS. MailKit throws if the server does not advertise STARTTLS - that is
            // the intended behavior (never silently fall back to plaintext).
            return settings.SmtpPort == 465
                ? SecureSocketOptions.SslOnConnect
                : SecureSocketOptions.StartTls;
        }

        // Encryption off: permitted ONLY behind the explicit allow-insecure opt-in
        // (trusted local/LAN relays that genuinely cannot do TLS).
        return settings.SmtpAllowInsecure ? SecureSocketOptions.None : null;
    }

    /// <summary>
    /// M9/(29): builds the email subject. Belt-and-braces: CR/LF in the job name is
    /// stripped so a hand-edited name cannot inject MIME headers. Extracted (internal
    /// static, same precedent as BuildHtmlBody) so the sanitization is directly
    /// unit-testable.
    /// </summary>
    internal static string BuildSubject(NotificationPayload payload, string statusWord)
    {
        var safeJobName = payload.JobName.Replace('\r', ' ').Replace('\n', ' ');
        return $"[FopherSync] {safeJobName} - {statusWord}";
    }

    /// <summary>
    /// N2: builds the email HTML body. Every payload field interpolated into markup
    /// (JobName, Summary, ErrorDetails) is HTML-encoded; numeric/format fields are safe.
    /// </summary>
    internal static string BuildHtmlBody(NotificationPayload payload)
    {
        var isFailure = payload.Status == JobStatus.Failed || payload.Status == JobStatus.AbortedBySafetyGuard;
        var isWarning = payload.Status == JobStatus.Warning;
        var statusWord = isFailure ? "FAILED" : (isWarning ? "WARNING" : "SUCCESS");
        var statusColor = isFailure ? "#D32F2F" : (isWarning ? "#F57C00" : "#388E3C");

        return $"""
        <div style="font-family: -apple-system, BlinkMacSystemFont, 'Segoe UI', Roboto, Helvetica, Arial, sans-serif; max-width: 600px; margin: 0 auto; border: 1px solid #333; border-radius: 8px; overflow: hidden; background-color: #1e1e1e; color: #ffffff;">
            <div style="background-color: {statusColor}; padding: 16px 24px;">
                <h2 style="margin: 0; color: #ffffff; font-size: 20px;">FopherSync: {statusWord}</h2>
                <p style="margin: 4px 0 0 0; color: #f0f0f0; font-size: 14px;">Job: {WebUtility.HtmlEncode(payload.JobName)}</p>
            </div>
            <div style="padding: 24px;">
                <p style="font-size: 16px; margin-top: 0;"><strong>Summary:</strong> {WebUtility.HtmlEncode(payload.Summary)}</p>
                <table style="width: 100%; border-collapse: collapse; margin-top: 16px; font-size: 14px;">
                    <tr style="border-bottom: 1px solid #333;"><td style="padding: 8px 0; color: #aaa;">Timestamp:</td><td style="padding: 8px 0; text-align: right;">{payload.Timestamp:yyyy-MM-dd HH:mm:ss} UTC</td></tr>
                    <tr style="border-bottom: 1px solid #333;"><td style="padding: 8px 0; color: #aaa;">Duration:</td><td style="padding: 8px 0; text-align: right;">{payload.DurationSeconds:F1} seconds</td></tr>
                    <tr style="border-bottom: 1px solid #333;"><td style="padding: 8px 0; color: #aaa;">Files Copied:</td><td style="padding: 8px 0; text-align: right;">{payload.FilesCopied:N0}</td></tr>
                    <tr style="border-bottom: 1px solid #333;"><td style="padding: 8px 0; color: #aaa;">Transferred:</td><td style="padding: 8px 0; text-align: right;">{NotificationPayload.FormatBytes(payload.BytesTransferred)}</td></tr>
                    <tr style="border-bottom: 1px solid #333;"><td style="padding: 8px 0; color: #aaa;">Errors:</td><td style="padding: 8px 0; text-align: right; color: {(payload.ErrorCount > 0 ? "#FF5252" : "inherit")};">{payload.ErrorCount}</td></tr>
                    <tr><td style="padding: 8px 0; color: #aaa;">Dry Run:</td><td style="padding: 8px 0; text-align: right;">{(payload.IsDryRun ? "Yes (Simulated)" : "No")}</td></tr>
                </table>
                {(string.IsNullOrEmpty(payload.ErrorDetails) ? "" : $"<div style='margin-top: 20px; background-color: #2a1b1b; padding: 12px; border-radius: 4px; border-left: 4px solid #D32F2F;'><p style='margin: 0; color: #FF8A80; font-family: monospace; font-size: 13px;'>{WebUtility.HtmlEncode(payload.ErrorDetails ?? string.Empty)}</p></div>")}
            </div>
            <div style="background-color: #141414; padding: 12px 24px; text-align: center; font-size: 12px; color: #777;">
                Sent automatically by FopherSync Desktop
            </div>
        </div>
        """;
    }
}
