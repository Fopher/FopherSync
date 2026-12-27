using System.Diagnostics;
using System.Text;
using FopherSync.Core.Models;
using FopherSync.Core.Security;
using FopherSync.Core.Services;

namespace FopherSync.Scheduler;

/// <summary>
/// Classification of the last SyncMasterSchedule failure, so the UI can give the
/// right remedy instead of always suggesting an Administrator run.
/// </summary>
public enum SchedulerErrorKind
{
    /// <summary>Unknown or unclassified failure.</summary>
    None,
    /// <summary>An Administrator run is required to register or update the task.</summary>
    ElevationRequired,
    /// <summary>schtasks create/update failed (access denied, invalid arguments, ...).</summary>
    CreateFailed,
    /// <summary>The existing task XML could not be merged (structure problem).</summary>
    MergeFailed,
    /// <summary>The existing task XML could not be read or decoded.</summary>
    ReadFailed
}

public class TaskSchedulerService
{
    /// <summary>
    /// The task name visible in Windows Task Scheduler (root folder).
    /// </summary>
    public const string TaskName = "FopherSync";
    private const string LegacyTaskName = "RoboCopyPlus";

    public string? LastError { get; private set; }
    public string? LastOutput { get; private set; }

    /// <summary>Classification of the last failure, so the UI can pick the right remedy.</summary>
    public SchedulerErrorKind LastErrorKind { get; private set; } = SchedulerErrorKind.None;

    private readonly List<string> _warnings = new();

    // M9/(5): housekeeping successes (e.g. a duplicate task removed cleanly) are kept
    // separate from failures so the UI can frame them correctly.
    private readonly List<string> _notices = new();

    /// <summary>
    /// H4(i): non-fatal issues from the last sync (advanced settings not applied,
    /// duplicate task not removable, ...). The UI must surface these; they are never
    /// Debug.WriteLine-only. M9/(5): housekeeping SUCCESSES (e.g. a duplicate task
    /// removed cleanly) travel in the separate Notices channel so they never sit
    /// under a failure-framed umbrella.
    /// </summary>
    public IReadOnlyList<string> Warnings => _warnings;

    /// <summary>Non-fatal housekeeping successes from the last sync (M9/(5)).</summary>
    public IReadOnlyList<string> Notices => _notices;

    /// <summary>Returns the accumulated warnings and clears the list (for one-time display).</summary>
    public IReadOnlyList<string> DrainWarnings()
    {
        var copy = _warnings.ToList();
        _warnings.Clear();
        return copy;
    }

    /// <summary>Returns the accumulated notices and clears the list (for one-time display).</summary>
    public IReadOnlyList<string> DrainNotices()
    {
        var copy = _notices.ToList();
        _notices.Clear();
        return copy;
    }

    /// <summary>
    /// Creates or updates the master daily scheduled task using schtasks.exe.
    /// The task is named "FopherSync" in the root of Task Scheduler.
    /// </summary>
    public bool SyncMasterSchedule(AppSettings settings, string executablePath, bool requireHighestPrivileges = false)
    {
        LastError = null;
        LastOutput = null;
        LastErrorKind = SchedulerErrorKind.None;
        _warnings.Clear();
        _notices.Clear();

        var success = SyncMasterScheduleCore(settings, executablePath, requireHighestPrivileges);

        // M4(b): on every successful sync, scan for leftover duplicate FopherSync* tasks
        // and consolidate them (heals forks the old fallback could have created).
        if (success)
            ConsolidateDuplicateTasks();

        return success;
    }

    private bool SyncMasterScheduleCore(AppSettings settings, string executablePath, bool requireHighestPrivileges)
    {
        try
        {
            // Clean up any legacy task if it still exists
            try { RunSchtasks($"/Delete /TN \"{LegacyTaskName}\" /F"); } catch { }
            try { RunSchtasks($"/Delete /TN \"RoboCopyPlus Backup\" /F"); } catch { }

            if (!settings.ScheduleEnabled)
            {
                // Delete the task if schedule is disabled
                DeleteTask();
                return true;
            }

            // Convert scheduled time in user's chosen timezone to local machine time for Windows Task Scheduler
            var localTriggerTime = TimeZoneHelper.GetLocalScheduledTime(settings.TimeZoneId, settings.ScheduledTime);
            var triggerTime = $"{localTriggerTime.Hours:D2}:{localTriggerTime.Minutes:D2}";

            // Build /TR value: \"C:\path\to\FopherSync.exe\" --run-all-scheduled
            var trInner = "\\\"" + executablePath + "\\\" --run-all-scheduled";

            bool isElevated = ElevationHelper.IsElevated();
            if (!isElevated)
            {
                if (TryGetExistingElevatedTaskMatch(TaskName, triggerTime, executablePath))
                {
                    LastOutput = "Existing elevated scheduled task is already up to date.";
                    return true;
                }

                if (requireHighestPrivileges)
                {
                    LastErrorKind = SchedulerErrorKind.ElevationRequired;
                    LastError = "Administrator privileges are required to register or update the scheduled task with 'Run with highest privileges' (needed for jobs using Backup Mode & Preserve NTFS Permissions). Restart FopherSync as Administrator or run 'Run Once Only - Enable Task Scheduler Backups.bat'.";
                    return false;
                }
            }

            // H4(ii): when the task already exists, update it via XML round-trip merge
            // (/Query /XML -> merge -> /Create /XML) instead of a blind /Create /F, so rich
            // definitions survive (the registrar .bat's -RunLevel Highest, manual tweaks).
            // Raw-byte capture + decode detection: schtasks emits UTF-8 bytes on current
            // Windows even though the declaration says UTF-16 (verified 2026-12-27), so a
            // blind UTF-16 decode corrupts the first character and the merge dies with
            // "Data at the root level is invalid. Line 1, position 1."
            var (xmlExit, xmlBytes, _) = RunSchtasksXml($"/Query /TN \"{TaskName}\" /XML");
            if (xmlExit == 0 && xmlBytes.Length > 0)
            {
                string existingXml;
                try
                {
                    existingXml = DecodeSchtasksXmlBytes(xmlBytes);
                }
                catch (Exception ex)
                {
                    // Never fall through to a blind /Create /F: the task exists, and
                    // recreating it would wipe rich definitions. Fail loudly instead.
                    LastErrorKind = SchedulerErrorKind.ReadFailed;
                    LastError = $"Could not read the existing scheduled task definition: {ex.Message}\nThe task was left untouched, and no fallback task was created.";
                    return false;
                }

                return UpdateExistingTask(existingXml, triggerTime, executablePath, requireHighestPrivileges, settings);
            }

            // Task does not exist: fresh creation (nothing to preserve), then advanced settings.
            // /SC DAILY = run every day; /TN = root task name; /RL HIGHEST = highest privileges.
            var rlFlag = (requireHighestPrivileges && isElevated) ? " /RL HIGHEST" : "";
            var args = "/Create /F" +
                       " /TN \"" + TaskName + "\"" +
                       " /SC DAILY" +
                       " /ST " + triggerTime +
                       " /TR \"" + trInner + "\"" +
                       rlFlag;

            var (exitCode, output, error) = RunSchtasks(args);

            if (exitCode != 0)
            {
                // M4(a): never fork a parallel "FopherSync Backup" task. Fail loudly; the UI
                // surfaces LastError so the user can act (e.g. restart as Administrator).
                LastErrorKind = SchedulerErrorKind.CreateFailed;
                LastError = $"schtasks /Create failed (exit {exitCode}):\n{error}\n{output}";
                return false;
            }

            LastOutput = output;

            // Apply wake-to-run and run-if-missed settings (failures surfaced via Warnings)
            ApplyAdvancedSettings(settings, TaskName);

            return true;
        }
        catch (Exception ex)
        {
            LastError = $"Exception: {ex.Message}";
            Debug.WriteLine($"Failed to sync master scheduled task: {ex}");
            return false;
        }
    }

    private bool UpdateExistingTask(string existingXml, string triggerTime, string executablePath, bool requireHighestPrivileges, AppSettings settings)
    {
        string mergedXml;
        try
        {
            mergedXml = TaskXmlMerger.Merge(existingXml, triggerTime, executablePath, requireHighestPrivileges, settings.WakeToRun);
        }
        catch (Exception ex)
        {
            LastErrorKind = SchedulerErrorKind.MergeFailed;
            LastError = $"Could not merge settings into the existing scheduled task definition: {ex.Message}\nThe task was left untouched, and no fallback task was created.";
            return false;
        }

        var tempFile = Path.Combine(Path.GetTempPath(), $"FopherSync-task-{Guid.NewGuid():N}.xml");
        try
        {
            // Write UTF-16LE with BOM. UnicodeEncoding(false, true): first arg is
            // endianness (false = LE), second is BOM. Probe 2026-12-27: schtasks /Create
            // /XML accepts UTF-16LE with or without BOM (create-exit=0 both ways).
            File.WriteAllText(tempFile, mergedXml, new UnicodeEncoding(false, true));

            var (exitCode, output, error) = RunSchtasks($"/Create /TN \"{TaskName}\" /XML \"{tempFile}\" /F");
            if (exitCode != 0)
            {
                // M4(a): fail loudly — never fork a parallel task. A common cause is a
                // non-elevated app updating an elevated task (access denied).
                LastErrorKind = SchedulerErrorKind.CreateFailed;
                LastError = $"schtasks /Create /XML failed (exit {exitCode}):\n{error}\n{output}\n\nThe existing task was left untouched and no fallback task was created. If this task was registered with 'Run with highest privileges', restart FopherSync as Administrator to update it.";
                return false;
            }

            LastOutput = output;
            // Settings were already applied through the merged XML; no separate ApplyAdvancedSettings needed.
            return true;
        }
        finally
        {
            try { if (File.Exists(tempFile)) File.Delete(tempFile); } catch { }
        }
    }

    /// <summary>
    /// M4(b): scans Task Scheduler for leftover duplicate FopherSync* tasks and removes
    /// everything but the canonical root task. Heals forks the old fallback could have created.
    /// </summary>
    private void ConsolidateDuplicateTasks()
    {
        try
        {
            var (exitCode, output, error) = RunSchtasks("/Query /FO CSV /NH");
            if (exitCode != 0)
            {
                _warnings.Add($"Duplicate task scan skipped (schtasks query failed): {error}");
                return;
            }

            foreach (var name in IdentifyDuplicateFopherSyncTasks(output))
            {
                var (delExit, _, delError) = RunSchtasks($"/Delete /TN \"{name}\" /F");
                if (delExit == 0)
                    // M9/(5): housekeeping success, not a failure - notices channel.
                    _notices.Add($"Removed duplicate scheduled task '{name}' (consolidated into '{TaskName}').");
                else
                    _warnings.Add($"Could not remove duplicate scheduled task '{name}': {delError}");
            }
        }
        catch (Exception ex)
        {
            _warnings.Add($"Duplicate task scan failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Pure CSV classifier: returns task names that are duplicates of the canonical
    /// "FopherSync" root task (e.g. "FopherSync Backup"). CSV rows look like
    /// "TaskName","Next Run Time","Status"; root tasks carry no folder prefix.
    /// </summary>
    public static List<string> IdentifyDuplicateFopherSyncTasks(string csvOutput)
    {
        var duplicates = new List<string>();
        foreach (var line in csvOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = line.Split(',');
            if (parts.Length == 0) continue;

            var name = parts[0].Trim('"', '\\', ' ');
            if (name.StartsWith("FopherSync", StringComparison.OrdinalIgnoreCase)
                && !name.Equals(TaskName, StringComparison.OrdinalIgnoreCase))
            {
                duplicates.Add(name);
            }
        }
        return duplicates;
    }

    /// <summary>
    /// Deletes the "FopherSync" task from Task Scheduler (ignores if not found).
    /// </summary>
    public void DeleteTask()
    {
        try
        {
            RunSchtasks($"/Delete /TN \"{TaskName}\" /F");
        }
        catch { }
    }

    /// <summary>
    /// Checks if the task exists in Task Scheduler.
    /// </summary>
    public bool TaskExists()
    {
        try
        {
            var (exitCode, _, _) = RunSchtasks($"/Query /TN \"{TaskName}\"");
            return exitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Apply WakeToRun and StartWhenAvailable via PowerShell (schtasks.exe doesn't expose these flags directly).
    /// H4(i): failures are recorded in Warnings (surfaced by the UI), never Debug.WriteLine-only.
    /// </summary>
    private void ApplyAdvancedSettings(AppSettings settings, string taskName = TaskName)
    {
        try
        {
            // PowerShell to modify the registered task's settings
            var psScript =
                $"$t = Get-ScheduledTask -TaskName '{taskName}' -ErrorAction Stop; " +
                $"$t.Settings.WakeToRun = ${(settings.WakeToRun ? "true" : "false")}; " +
                // AGENTS.md invariant: StartWhenAvailable is ALWAYS true (run ASAP when the
                // scheduled time was missed). The old CatchupIfMissed setting could turn it
                // off; it is clamped here (the dead setting was removed with L2 in M9).
                $"$t.Settings.StartWhenAvailable = $true; " +
                $"$t.Settings.DisallowStartIfOnBatteries = $false; " +
                $"$t.Settings.StopIfGoingOnBatteries = $false; " +
                $"$t.Settings.ExecutionTimeLimit = [System.Xml.XmlConvert]::ToString([TimeSpan]::FromHours(12)); " +
                $"Set-ScheduledTask -InputObject $t | Out-Null";

            var psi = new ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = $"-NoProfile -ExecutionPolicy Bypass -Command \"{psScript}\"",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };

            using var proc = Process.Start(psi);
            proc?.WaitForExit(15000);

            if (proc != null && proc.ExitCode != 0)
            {
                var err = proc.StandardError.ReadToEnd();
                // H4(i): surfaced to the caller (UI) instead of Debug.WriteLine only.
                // Non-fatal: the task still exists and will fire, just without wake/catch-up.
                _warnings.Add($"Advanced task settings (wake-to-run, catch-up, battery, time limit) could not be applied to '{taskName}': {err.Trim()}");
            }
        }
        catch (Exception ex)
        {
            _warnings.Add($"Advanced task settings for '{taskName}' could not be applied: {ex.Message}");
        }
    }

    private static bool TryGetExistingElevatedTaskMatch(string taskName, string triggerTime, string executablePath)
    {
        try
        {
            var (exitCode, output, _) = RunSchtasks($"/Query /TN \"{taskName}\" /XML");
            if (exitCode != 0 || string.IsNullOrWhiteSpace(output)) return false;

            return output.Contains("<RunLevel>HighestAvailable</RunLevel>", StringComparison.OrdinalIgnoreCase)
                && output.Contains($"T{triggerTime}:", StringComparison.OrdinalIgnoreCase)
                && output.Contains(executablePath, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Runs schtasks.exe with the given arguments and returns (exitCode, stdout, stderr).
    /// </summary>
    /// <param name="arguments">schtasks arguments.</param>
    /// <param name="outputEncoding">
    /// Optional stdout encoding. `/Query /XML` emits UTF-16LE; pass System.Text.Encoding.Unicode
    /// for those calls so the XML text is not mangled by the default console code page.
    /// </param>
    private static (int exitCode, string output, string error) RunSchtasks(string arguments, System.Text.Encoding? outputEncoding = null)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "schtasks.exe",
            Arguments = arguments,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        if (outputEncoding != null)
            psi.StandardOutputEncoding = outputEncoding;

        using var process = Process.Start(psi);
        if (process == null)
        {
            return (-1, string.Empty, "Failed to launch schtasks.exe process.");
        }

        var output = process.StandardOutput.ReadToEnd();
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit(15000);

        return (process.ExitCode, output.Trim(), error.Trim());
    }

    /// <summary>
    /// Runs schtasks.exe and returns (exitCode, raw stdout bytes, stderr). Used for
    /// /Query /XML calls where the byte-level encoding must be detected rather than
    /// assumed (see DecodeSchtasksXmlBytes). Other callers keep the text-based
    /// RunSchtasks.
    /// </summary>
    private static (int exitCode, byte[] output, string error) RunSchtasksXml(string arguments)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "schtasks.exe",
            Arguments = arguments,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        using var process = Process.Start(psi);
        if (process == null)
        {
            return (-1, Array.Empty<byte>(), "Failed to launch schtasks.exe process.");
        }

        byte[] output;
        using (var ms = new MemoryStream())
        {
            process.StandardOutput.BaseStream.CopyTo(ms);
            output = ms.ToArray();
        }
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit(15000);

        return (process.ExitCode, output, error.Trim());
    }

    /// <summary>
    /// Decodes raw bytes captured from `schtasks /Query ... /XML` into an XML string.
    /// schtasks emits UTF-8 bytes on current Windows even though the declaration says
    /// UTF-16, so a blind UTF-16 decode corrupts the first character ("Data at the
    /// root level is invalid. Line 1, position 1."). Detection order: explicit BOM
    /// (UTF-8 / UTF-16LE / UTF-16BE), then a NUL-pattern sample of the first 64 bytes
    /// (UTF-16 ASCII text alternates NUL bytes), then strict UTF-8 (throws on invalid
    /// bytes rather than silently degrading). Throws InvalidDataException on empty
    /// input; never returns a fallback string.
    /// </summary>
    public static string DecodeSchtasksXmlBytes(byte[] bytes)
    {
        if (bytes == null || bytes.Length == 0)
            throw new InvalidDataException("The scheduled-task XML query returned no bytes; cannot decode.");

        try
        {
            // 1. Explicit BOM wins.
            if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
                return new UTF8Encoding(false, true).GetString(bytes, 3, bytes.Length - 3);
            if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
                return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
            if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
                return Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);

            // 2. NUL-pattern heuristic on the first 64 bytes: UTF-16LE ASCII text puts
            //    NULs at odd indices, UTF-16BE at even indices. Require at least a quarter
            //    of the sample to be NULs on one side and strictly more than the other, so
            //    stray NULs in UTF-8 text cannot misfire.
            int sample = Math.Min(64, bytes.Length);
            int oddNuls = 0, evenNuls = 0;
            for (int i = 0; i < sample; i++)
            {
                if (bytes[i] != 0) continue;
                if ((i & 1) == 1) oddNuls++; else evenNuls++;
            }
            if (oddNuls >= sample / 4 && oddNuls > evenNuls)
                return Encoding.Unicode.GetString(bytes);
            if (evenNuls >= sample / 4 && evenNuls > oddNuls)
                return Encoding.BigEndianUnicode.GetString(bytes);

            // 3. Strict UTF-8: invalid bytes throw instead of replacing with U+FFFD.
            return new UTF8Encoding(false, true).GetString(bytes);
        }
        catch (DecoderFallbackException ex)
        {
            throw new InvalidDataException("The scheduled-task XML query output could not be decoded (invalid UTF-8 bytes).", ex);
        }
    }

    // Legacy cleanup helper — removes old per-job tasks if they exist
    public void CleanupLegacyTasks()
    {
        try
        {
            var (_, output, _) = RunSchtasks("/Query /FO CSV /NH");
            foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                // CSV format: "\\TaskName","Next Run Time","Status"
                var parts = line.Split(',');
                if (parts.Length > 0)
                {
                    var name = parts[0].Trim('"', '\\', ' ');
                    if (name.StartsWith("RoboCopyPlus_") && name != TaskName)
                    {
                        RunSchtasks($"/Delete /TN \"{name}\" /F");
                    }
                }
            }
        }
        catch { }
    }
}
