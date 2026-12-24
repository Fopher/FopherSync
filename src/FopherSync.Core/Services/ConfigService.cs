using System.Text.Json;
using FopherSync.Core.Models;
using FopherSync.Core.Security;

namespace FopherSync.Core.Services;

public class ConfigService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private readonly List<string> _loadWarnings = new();

    /// <summary>
    /// Warnings recorded during Load* calls (e.g. a corrupt config file was quarantined).
    /// Accumulates across calls; consumers surface these to the user (GUI dialog) or a log (headless).
    /// </summary>
    public IReadOnlyList<string> LoadWarnings => _loadWarnings;

    /// <summary>Returns the accumulated load warnings and clears the list (for one-time display).</summary>
    public IReadOnlyList<string> DrainLoadWarnings()
    {
        var copy = _loadWarnings.ToList();
        _loadWarnings.Clear();
        return copy;
    }

    public string ConfigDirectory { get; }
    public string JobsFilePath => Path.Combine(ConfigDirectory, "jobs.json");
    public string SettingsFilePath => Path.Combine(ConfigDirectory, "settings.json");
    public string DatabaseFilePath => Path.Combine(ConfigDirectory, "history.db");
    public string DefaultLogDirectory => Path.Combine(ConfigDirectory, "logs");

    public ConfigService(string? customBaseDirectory = null)
    {
        if (!string.IsNullOrEmpty(customBaseDirectory))
        {
            ConfigDirectory = customBaseDirectory;
        }
        else
        {
            var appData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            ConfigDirectory = Path.Combine(appData, "FopherSync");

            // Seamless migration from legacy directory if needed
            var legacyDir = Path.Combine(appData, "RoboCopyPlus");
            if (!Directory.Exists(ConfigDirectory) && Directory.Exists(legacyDir))
            {
                try
                {
                    Directory.CreateDirectory(ConfigDirectory);
                    foreach (var file in Directory.GetFiles(legacyDir))
                    {
                        var dest = Path.Combine(ConfigDirectory, Path.GetFileName(file));
                        if (!File.Exists(dest)) File.Copy(file, dest, true);
                    }
                    var legacyLogs = Path.Combine(legacyDir, "logs");
                    var destLogs = Path.Combine(ConfigDirectory, "logs");
                    if (Directory.Exists(legacyLogs))
                    {
                        Directory.CreateDirectory(destLogs);
                        foreach (var logFile in Directory.GetFiles(legacyLogs))
                        {
                            var dest = Path.Combine(destLogs, Path.GetFileName(logFile));
                            if (!File.Exists(dest)) File.Copy(logFile, dest, true);
                        }
                    }
                }
                catch { /* Ignore migration errors and continue */ }
            }
        }

        Directory.CreateDirectory(ConfigDirectory);
        Directory.CreateDirectory(DefaultLogDirectory);
    }

    public List<BackupJob> LoadJobs()
    {
        if (File.Exists(JobsFilePath))
        {
            try
            {
                var json = File.ReadAllText(JobsFilePath);
                var jobs = JsonSerializer.Deserialize<List<BackupJob>>(json, JsonOptions);
                if (jobs != null) return jobs;
                QuarantineCorruptFile(JobsFilePath, "the file could not be parsed (empty or invalid document).");
            }
            catch (Exception ex)
            {
                QuarantineCorruptFile(JobsFilePath, $"the file could not be read: {ex.Message}");
            }
        }

        // First run (no file) or a quarantined corrupt file: defaults live in memory only.
        // Never write defaults over disk: the user's data stays recoverable from the quarantine file.
        return CreateDefaultJobs();
    }

    private static List<BackupJob> CreateDefaultJobs()
    {
        // Safe default sample job (in-memory only; persisted solely by an explicit SaveJobs call)
        return new List<BackupJob>
        {
            new()
            {
                Name = "My Documents Backup",
                Description = "Safe incremental backup of Documents",
                SourcePath = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                DestinationPath = @"D:\Backups\Documents",
                Mode = BackupMode.Incremental,
                AbortIfSourceEmpty = true,
                RetryCount = 2,
                RetryWaitSeconds = 5,
                ThreadCount = 8
            }
        };
    }

    /// <summary>
    /// Moves a corrupt/unreadable config file aside so the app can start with in-memory defaults
    /// while the user can still recover the file. Never deletes; if the move fails (file locked),
    /// the original is left in place and a warning explains why.
    /// </summary>
    private void QuarantineCorruptFile(string filePath, string reason)
    {
        var fileName = Path.GetFileName(filePath);
        try
        {
            var quarantinePath = filePath + ".corrupt-" + DateTime.Now.ToString("yyyyMMdd-HHmmss-fff");
            File.Move(filePath, quarantinePath);
            _loadWarnings.Add($"{fileName} could not be used ({reason}). " +
                $"It was moved to {Path.GetFileName(quarantinePath)} so you can recover it. " +
                "Defaults are loaded in memory; your file was not overwritten.");
        }
        catch (Exception ex)
        {
            _loadWarnings.Add($"{fileName} could not be used ({reason}). " +
                $"It could NOT be quarantined ({ex.Message}). " +
                "The original file was left in place; defaults are loaded in memory only.");
        }
    }

    public void SaveJobs(List<BackupJob> jobs)
    {
        var json = JsonSerializer.Serialize(jobs, JsonOptions);
        var tempFile = JobsFilePath + ".tmp";
        File.WriteAllText(tempFile, json);
        File.Move(tempFile, JobsFilePath, true);
    }

    public AppSettings LoadSettings()
    {
        AppSettings? settings = null;
        if (File.Exists(SettingsFilePath))
        {
            try
            {
                var json = File.ReadAllText(SettingsFilePath);
                settings = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions);
                if (settings == null)
                {
                    QuarantineCorruptFile(SettingsFilePath, "the file could not be parsed (empty or invalid document).");
                }
            }
            catch (Exception ex)
            {
                QuarantineCorruptFile(SettingsFilePath, $"the file could not be read: {ex.Message}");
                settings = null;
            }
        }

        if (settings != null)
        {
            // Detect legacy plain-text secrets on disk BEFORE decrypting (one-time migration trigger, H2).
            bool needsSecretMigration = HasLegacyPlainSecret(settings);

            // Decrypt DPAPI-encrypted secrets into in-memory plaintext.
            // Unprotect passes legacy plain text through unchanged, so old files keep working.
            settings.RemoteServer.ServerPassword = DpapiHelper.Unprotect(settings.RemoteServer.ServerPassword);
            settings.Notifications.SmtpPassword = DpapiHelper.Unprotect(settings.Notifications.SmtpPassword);
            settings.Notifications.NtfyToken = DpapiHelper.Unprotect(settings.Notifications.NtfyToken);
            settings.Notifications.DiscordWebhookUrl = DpapiHelper.Unprotect(settings.Notifications.DiscordWebhookUrl);

            if (string.IsNullOrEmpty(settings.LogDirectory))
                settings.LogDirectory = DefaultLogDirectory;

            // M6/N1: warn when email alerts are configured in a state that is now refused
            // (TLS off and insecure opt-in off), so an upgraded plaintext-relay user sees
            // why alerts stopped instead of discovering it only in the run log.
            if (settings.Notifications.SmtpEnabled
                && !settings.Notifications.SmtpUseSsl
                && !settings.Notifications.SmtpAllowInsecure)
            {
                _loadWarnings.Add("Email alerts will be refused: TLS encryption is off and the 'Allow insecure' opt-in is not enabled. " +
                    "Turn on 'Use TLS encryption' in Settings, or enable the opt-in for a trusted local relay that cannot do TLS.");
            }

            // One-time migration: re-save so the disk copy gets DPAPI-protected.
            // A protection failure must not crash startup; the in-memory values still work
            // and the file keeps its previous (plain) form until a save succeeds.
            if (needsSecretMigration)
            {
                try
                {
                    SaveSettings(settings);
                }
                catch (Exception ex)
                {
                    _loadWarnings.Add($"Stored secrets could not be migrated to Windows encryption: {ex.Message}. " +
                        "They remain on disk in their previous form until a save succeeds.");
                }
            }

            return settings;
        }

        // First run (no file) or a quarantined corrupt file: defaults in memory only, never written over disk.
        return CreateDefaultSettings();
    }

    private static bool HasLegacyPlainSecret(AppSettings settings)
    {
        return IsLegacyPlain(settings.RemoteServer.ServerPassword)
            || IsLegacyPlain(settings.Notifications.SmtpPassword)
            || IsLegacyPlain(settings.Notifications.NtfyToken)
            || IsLegacyPlain(settings.Notifications.DiscordWebhookUrl);
    }

    private static bool IsLegacyPlain(string? storedValue)
    {
        return !string.IsNullOrEmpty(storedValue) && !storedValue.StartsWith(DpapiHelper.Prefix, StringComparison.Ordinal);
    }

    private AppSettings CreateDefaultSettings()
    {
        return new AppSettings
        {
            LogDirectory = DefaultLogDirectory,
            StartMinimizedToTray = false,
            MinimizeOnClose = false
        };
    }

    public void SaveSettings(AppSettings settings)
    {
        // Temporarily encrypt secrets for disk serialization.
        // Fail closed: DpapiHelper.Protect throws SecretProtectionException on failure
        // rather than returning plain text, so a secret is never persisted unencrypted.
        var rawServerPass = settings.RemoteServer.ServerPassword;
        var rawSmtpPass = settings.Notifications.SmtpPassword;
        var rawNtfyToken = settings.Notifications.NtfyToken;
        var rawDiscordWebhook = settings.Notifications.DiscordWebhookUrl;

        try
        {
            settings.RemoteServer.ServerPassword = DpapiHelper.Protect(rawServerPass);
            settings.Notifications.SmtpPassword = DpapiHelper.Protect(rawSmtpPass);
            settings.Notifications.NtfyToken = DpapiHelper.Protect(rawNtfyToken);
            settings.Notifications.DiscordWebhookUrl = DpapiHelper.Protect(rawDiscordWebhook);

            var json = JsonSerializer.Serialize(settings, JsonOptions);
            var tempFile = SettingsFilePath + ".tmp";
            File.WriteAllText(tempFile, json);
            File.Move(tempFile, SettingsFilePath, true);
        }
        finally
        {
            // Restore in-memory plain text secrets immediately
            settings.RemoteServer.ServerPassword = rawServerPass;
            settings.Notifications.SmtpPassword = rawSmtpPass;
            settings.Notifications.NtfyToken = rawNtfyToken;
            settings.Notifications.DiscordWebhookUrl = rawDiscordWebhook;
        }
    }
}
