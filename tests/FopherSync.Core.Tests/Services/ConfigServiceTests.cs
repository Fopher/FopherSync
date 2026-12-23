using FopherSync.Core.Models;
using FopherSync.Core.Security;
using FopherSync.Core.Services;

namespace FopherSync.Core.Tests;

// Tests for C1 (corrupt config files are quarantined, defaults load in memory only,
// a warning is recorded, and disk is never auto-overwritten) and H2 (DiscordWebhookUrl
// is DPAPI-protected symmetric with the other secrets, and legacy plain-text secrets
// found on disk are migrated to DPAPI on load).
public class ConfigServiceTests : IDisposable
{
    private readonly List<string> _tempDirs = new();

    public void Dispose()
    {
        foreach (var dir in _tempDirs)
        {
            try
            {
                if (Directory.Exists(dir))
                    Directory.Delete(dir, recursive: true);
            }
            catch
            {
                // best-effort cleanup of temp config directories
            }
        }
        GC.SuppressFinalize(this);
    }

    private string NewConfigDir()
    {
        var dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "fs_cfg_" + Guid.NewGuid().ToString("N")));
        _tempDirs.Add(dir.FullName);
        return dir.FullName;
    }

    // ---------- C1: corrupt jobs.json ----------

    [Fact]
    public void LoadJobs_CorruptFile_Quarantined_DefaultsInMemory_NoOverwrite_Warning()
    {
        var dir = NewConfigDir();
        var svc = new ConfigService(dir);
        var corruptContent = "{ this is not valid json !!!";
        File.WriteAllText(svc.JobsFilePath, corruptContent);

        var jobs = svc.LoadJobs();

        // Defaults returned in memory (the sample job).
        Assert.Single(jobs);
        Assert.Equal("My Documents Backup", jobs[0].Name);

        // Original file was moved aside; the quarantined copy preserves the content.
        Assert.False(File.Exists(svc.JobsFilePath));
        var quarantined = Directory.GetFiles(dir, "jobs.json.corrupt-*");
        Assert.Single(quarantined);
        Assert.Equal(corruptContent, File.ReadAllText(quarantined[0]));

        // Never auto-overwrite: defaults were NOT written back to disk.
        Assert.False(File.Exists(svc.JobsFilePath));

        // A warning was recorded naming the file and the quarantine move.
        var warnings = svc.DrainLoadWarnings();
        Assert.NotEmpty(warnings);
        Assert.Contains(warnings, w => w.Contains("jobs.json") && w.Contains("could not be used"));
        // Draining clears the list (one-time display semantics).
        Assert.Empty(svc.LoadWarnings);
    }

    [Fact]
    public void LoadJobs_CorruptSettings_Quarantined_DefaultsInMemory_NoOverwrite_Warning()
    {
        var dir = NewConfigDir();
        var svc = new ConfigService(dir);
        File.WriteAllText(svc.SettingsFilePath, "{{{{ not json");

        var settings = svc.LoadSettings();

        // Defaults in memory with the standard log directory.
        Assert.Equal(svc.DefaultLogDirectory, settings.LogDirectory);

        // Quarantined, content preserved, nothing written over disk.
        Assert.False(File.Exists(svc.SettingsFilePath));
        var quarantined = Directory.GetFiles(dir, "settings.json.corrupt-*");
        Assert.Single(quarantined);
        Assert.Equal("{{{{ not json", File.ReadAllText(quarantined[0]));
        Assert.False(File.Exists(svc.SettingsFilePath));

        var warnings = svc.DrainLoadWarnings();
        Assert.NotEmpty(warnings);
        Assert.Contains(warnings, w => w.Contains("settings.json") && w.Contains("could not be used"));
    }

    [Fact]
    public void LoadJobs_NullDocument_Quarantined_AsCorrupt()
    {
        var dir = NewConfigDir();
        var svc = new ConfigService(dir);
        File.WriteAllText(svc.JobsFilePath, "null");

        var jobs = svc.LoadJobs();

        Assert.Single(jobs); // defaults in memory
        Assert.False(File.Exists(svc.JobsFilePath));
        Assert.Single(Directory.GetFiles(dir, "jobs.json.corrupt-*"));
        Assert.NotEmpty(svc.LoadWarnings);
    }

    [Fact]
    public void LoadJobs_LockedCorruptFile_OriginalLeftInPlace_WarningSaysNotQuarantined()
    {
        var dir = NewConfigDir();
        var svc = new ConfigService(dir);
        File.WriteAllText(svc.JobsFilePath, "{ broken");

        // Hold an exclusive lock so both the read and the quarantine move fail.
        using (var lockStream = new FileStream(svc.JobsFilePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var jobs = svc.LoadJobs();

            Assert.Single(jobs); // defaults still load in memory
            Assert.True(File.Exists(svc.JobsFilePath)); // original untouched
            Assert.Empty(Directory.GetFiles(dir, "jobs.json.corrupt-*")); // nothing was moved
            var warnings = svc.LoadWarnings;
            Assert.Contains(warnings, w => w.Contains("could NOT be quarantined"));
        }

        // After the lock releases, the next load quarantines successfully.
        svc.LoadJobs();
        Assert.False(File.Exists(svc.JobsFilePath));
        Assert.Single(Directory.GetFiles(dir, "jobs.json.corrupt-*"));
    }

    // ---------- C1: healthy / first-run behavior ----------

    [Fact]
    public void LoadJobs_ValidFile_LoadedUntouched_NoWarnings()
    {
        var dir = NewConfigDir();
        var svc = new ConfigService(dir);
        var jobsToSave = new List<BackupJob>
        {
            new() { Name = "Round Trip Job", SourcePath = @"C:\src", DestinationPath = @"D:\dst" }
        };
        svc.SaveJobs(jobsToSave);
        var jsonBefore = File.ReadAllText(svc.JobsFilePath);

        var loaded = svc.LoadJobs();

        Assert.Single(loaded);
        Assert.Equal("Round Trip Job", loaded[0].Name);
        Assert.Equal(jsonBefore, File.ReadAllText(svc.JobsFilePath)); // file untouched
        Assert.Empty(svc.LoadWarnings);
        Assert.Empty(Directory.GetFiles(dir, "*.corrupt-*"));
    }

    [Fact]
    public void LoadJobs_MissingFile_DefaultsInMemory_NoFileCreated_NoWarnings()
    {
        var dir = NewConfigDir();
        var svc = new ConfigService(dir);

        var jobs = svc.LoadJobs();

        Assert.Single(jobs); // sample default in memory
        Assert.False(File.Exists(svc.JobsFilePath)); // first run does NOT seed the file
        Assert.Empty(svc.LoadWarnings);
    }

    [Fact]
    public void LoadSettings_MissingFile_DefaultsInMemory_NoFileCreated_NoWarnings()
    {
        var dir = NewConfigDir();
        var svc = new ConfigService(dir);

        var settings = svc.LoadSettings();

        Assert.Equal(svc.DefaultLogDirectory, settings.LogDirectory);
        Assert.False(File.Exists(svc.SettingsFilePath));
        Assert.Empty(svc.LoadWarnings);
    }

    // ---------- H2: DiscordWebhookUrl protection ----------

    [Fact]
    public void SaveSettings_ProtectsDiscordWebhookUrl_OnDisk_AndRestoresInMemory()
    {
        var dir = NewConfigDir();
        var svc = new ConfigService(dir);
        var settings = new AppSettings();
        settings.Notifications.DiscordWebhookUrl = "https://discord.com/api/webhooks/token123/abc";
        settings.Notifications.NtfyToken = "tk_abc";

        svc.SaveSettings(settings);

        // Disk holds only the DPAPI form; the plain URL never touches the file.
        var rawJson = File.ReadAllText(svc.SettingsFilePath);
        Assert.DoesNotContain("discord.com/api/webhooks/token123", rawJson);
        Assert.Contains(DpapiHelper.Prefix, rawJson);

        // In-memory object keeps its plain values after save.
        Assert.Equal("https://discord.com/api/webhooks/token123/abc", settings.Notifications.DiscordWebhookUrl);
        Assert.Equal("tk_abc", settings.Notifications.NtfyToken);

        // Round-trip through a fresh service instance.
        var loaded = new ConfigService(dir).LoadSettings();
        Assert.Equal("https://discord.com/api/webhooks/token123/abc", loaded.Notifications.DiscordWebhookUrl);
        Assert.Equal("tk_abc", loaded.Notifications.NtfyToken);
    }

    [Fact]
    public void LoadSettings_LegacyPlainSecrets_MigratedToDpapiOnLoad()
    {
        var dir = NewConfigDir();
        var svc = new ConfigService(dir);

        // Simulate a legacy settings.json: plain-text webhook + plain-text server password.
        var legacyJson = """
        {
          "RemoteServer": { "ServerPassword": "old-plain-pass" },
          "Notifications": { "DiscordWebhookUrl": "https://discord.com/api/webhooks/legacy-plain" }
        }
        """;
        File.WriteAllText(svc.SettingsFilePath, legacyJson);

        var loaded = svc.LoadSettings();

        // In-memory values work immediately (Unprotect passes legacy plain text through).
        Assert.Equal("old-plain-pass", loaded.RemoteServer.ServerPassword);
        Assert.Equal("https://discord.com/api/webhooks/legacy-plain", loaded.Notifications.DiscordWebhookUrl);

        // One-time migration rewrote the disk copy under DPAPI protection.
        var rawJson = File.ReadAllText(svc.SettingsFilePath);
        Assert.DoesNotContain("old-plain-pass", rawJson);
        Assert.DoesNotContain("legacy-plain", rawJson);
        Assert.Contains(DpapiHelper.Prefix, rawJson);

        // Migration succeeded quietly: no warnings.
        Assert.Empty(svc.LoadWarnings);

        // Values survive another round-trip after migration.
        var reload = new ConfigService(dir).LoadSettings();
        Assert.Equal("old-plain-pass", reload.RemoteServer.ServerPassword);
        Assert.Equal("https://discord.com/api/webhooks/legacy-plain", reload.Notifications.DiscordWebhookUrl);
    }

    [Fact]
    public void SaveSettings_AlreadyProtectedSecrets_NotDoubleProtected()
    {
        var dir = NewConfigDir();
        var svc = new ConfigService(dir);
        var settings = new AppSettings();
        settings.Notifications.DiscordWebhookUrl = "https://example.com/webhooks/xyz";
        svc.SaveSettings(settings);

        // Reload (already protected -> no migration trigger) and save again.
        var loaded = svc.LoadSettings();
        Assert.Empty(svc.LoadWarnings);
        svc.SaveSettings(loaded);

        var rawJson = File.ReadAllText(svc.SettingsFilePath);
        Assert.DoesNotContain("DPAPI:DPAPI:", rawJson);
        Assert.DoesNotContain("example.com/webhooks/xyz", rawJson);

        var reload = new ConfigService(dir).LoadSettings();
        Assert.Equal("https://example.com/webhooks/xyz", reload.Notifications.DiscordWebhookUrl);
    }

    [Fact]
    public void SaveSettings_EmptySecrets_StayEmpty_NotProtected()
    {
        var dir = NewConfigDir();
        var svc = new ConfigService(dir);
        var settings = new AppSettings(); // all secret fields empty

        svc.SaveSettings(settings);

        var rawJson = File.ReadAllText(svc.SettingsFilePath);
        Assert.DoesNotContain(DpapiHelper.Prefix, rawJson); // "" is not wrapped in DPAPI:

        var loaded = new ConfigService(dir).LoadSettings();
        Assert.Equal("", loaded.Notifications.DiscordWebhookUrl);
        Assert.Equal("", loaded.Notifications.NtfyToken);
    }

    // ---------- M6/N1: plaintext SMTP config warns at load ----------

    [Fact]
    public void LoadSettings_PlaintextSmtpWithoutOptIn_Warns()
    {
        var dir = NewConfigDir();
        var svc = new ConfigService(dir);
        File.WriteAllText(svc.SettingsFilePath,
            """
            {"Notifications": {"SmtpEnabled": true, "SmtpUseSsl": false}}
            """);

        svc.LoadSettings();

        // Upgraded plaintext-relay users must see WHY alerts stopped, not just find it in the run log.
        Assert.Contains(svc.LoadWarnings, w => w.Contains("Email alerts will be refused"));
    }

    [Fact]
    public void LoadSettings_PlaintextSmtpWithOptIn_NoWarning()
    {
        var dir = NewConfigDir();
        var svc = new ConfigService(dir);
        File.WriteAllText(svc.SettingsFilePath,
            """
            {"Notifications": {"SmtpEnabled": true, "SmtpUseSsl": false, "SmtpAllowInsecure": true}}
            """);

        svc.LoadSettings();

        Assert.DoesNotContain(svc.LoadWarnings, w => w.Contains("Email alerts will be refused"));
    }

    [Fact]
    public void LoadSettings_TlsSmtp_NoWarning()
    {
        var dir = NewConfigDir();
        var svc = new ConfigService(dir);
        File.WriteAllText(svc.SettingsFilePath,
            """
            {"Notifications": {"SmtpEnabled": true, "SmtpUseSsl": true}}
            """);

        svc.LoadSettings();

        Assert.DoesNotContain(svc.LoadWarnings, w => w.Contains("Email alerts will be refused"));
    }

    [Fact]
    public void LoadSettings_SmtpDisabled_PlainConfig_NoWarning()
    {
        var dir = NewConfigDir();
        var svc = new ConfigService(dir);
        File.WriteAllText(svc.SettingsFilePath,
            """
            {"Notifications": {"SmtpEnabled": false, "SmtpUseSsl": false}}
            """);

        svc.LoadSettings();

        Assert.DoesNotContain(svc.LoadWarnings, w => w.Contains("Email alerts will be refused"));
    }
}