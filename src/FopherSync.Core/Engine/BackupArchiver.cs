using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using FopherSync.Core.Models;

namespace FopherSync.Core.Engine;

/// <summary>
/// Iterative backups: before a run, preserves the existing main backup as a sibling folder
/// named "{MainName}_yyyy-MM-dd" (adds "_HHmm" only if that date already exists),
/// and prunes the oldest archives beyond the retention count.
/// The main backup folder itself is never renamed or restructured.
/// </summary>
public static class BackupArchiver
{
    public static int ResolveRetention(BackupJob job, int globalDefault)
    {
        var n = job.UseGlobalRetention ? globalDefault : job.RetentionCount;
        // M1: an iterative backup must always keep at least one archive. With retention
        // resolving to 0 and KeepIterations on, Prune's Skip(0) would delete EVERY archive
        // including the one just created this run. The clamp makes that path unreachable.
        // Model defaults stay 0 (AppSettings.DefaultArchiveRetentionCount / BackupJob.
        // RetentionCount) - the clamp only protects a job that opted into iterations.
        return job.KeepIterations ? Math.Max(1, n) : Math.Max(0, n);
    }

    private static string TrimPath(string path) =>
        path.Trim().TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    /// <summary>
    /// Returns the main folder name and parent directory, or null if the destination
    /// is a drive/share root (which cannot have sibling archives).
    /// </summary>
    private static (string Name, string Parent)? SplitDestination(string destinationPath)
    {
        var trimmed = TrimPath(destinationPath);
        var name = Path.GetFileName(trimmed);
        var parent = Path.GetDirectoryName(trimmed);
        if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(parent)) return null;
        return (name, parent);
    }

    public static string ResolveArchivePath(string destinationPath, DateTime oldBackupTime)
    {
        var parts = SplitDestination(destinationPath)
            ?? throw new InvalidOperationException("Destination is a root and cannot be archived.");

        var basePath = Path.Combine(parts.Parent, $"{parts.Name}_{oldBackupTime:yyyy-MM-dd}");
        if (!Directory.Exists(basePath)) return basePath;

        var withMinutes = $"{basePath}_{oldBackupTime:HHmm}";
        if (!Directory.Exists(withMinutes)) return withMinutes;

        var withSeconds = $"{basePath}_{oldBackupTime:HHmmss}";
        if (!Directory.Exists(withSeconds)) return withSeconds;

        for (int i = 2; ; i++)
        {
            var candidate = $"{withSeconds}_{i}";
            if (!Directory.Exists(candidate)) return candidate;
        }
    }

    /// <summary>
    /// Copies the existing main backup into a new archive folder.
    /// Returns true if archived or nothing needed archiving; false on failure.
    /// </summary>
    public static async Task<bool> ArchiveAsync(
        BackupJob job,
        Action<string>? log,
        CancellationToken cancellationToken)
    {
        var dest = TrimPath(job.DestinationPath);

        if (SplitDestination(dest) == null)
        {
            log?.Invoke("[ARCHIVE] Destination is a drive/share root; iterative backups skipped.");
            return true;
        }

        bool hasContent;
        try
        {
            hasContent = Directory.Exists(dest) && Directory.EnumerateFileSystemEntries(dest).Any();
        }
        catch (Exception ex)
        {
            log?.Invoke($"[ARCHIVE] Could not inspect destination: {ex.Message}");
            return false;
        }

        if (!hasContent)
        {
            log?.Invoke("[ARCHIVE] No existing backup found; nothing to archive (first run).");
            return true;
        }

        // L4/(22): LastRunAt is normally DateTimeKind.Utc (set from record.EndTime, a
        // DateTime.UtcNow value), but settings round-trips can lose the Kind. ResolveArchivePath
        // formats the value as-is, so it must be local wall time: Utc converts, Local is a
        // no-op, and Unspecified is treated as already-local wall time (the only sensible
        // reading of a Kind-less timestamp that arrived from settings).
        DateTime oldTime;
        if (job.LastRunAt is { } lastRun)
        {
            oldTime = lastRun.Kind == DateTimeKind.Utc
                ? lastRun.ToLocalTime()
                : DateTime.SpecifyKind(lastRun, DateTimeKind.Local);
        }
        else
        {
            oldTime = Directory.GetLastWriteTime(dest);
        }

        var archivePath = ResolveArchivePath(dest, oldTime);
        log?.Invoke($"[ARCHIVE] Preserving previous backup -> {archivePath}");

        var copyFlags = job.PreserveSecurityPermissions ? "/B /COPY:DATS /DCOPY:DAT" : "/COPY:DAT /DCOPY:DAT";

        var psi = new ProcessStartInfo
        {
            FileName = "robocopy.exe",
            Arguments = $"{RoboCopyArgsBuilder.FormatPathForCli(dest)} \"{archivePath}\" *.* /E {copyFlags} " +
                        $"/R:{Math.Clamp(job.RetryCount, 0, 10)} /W:{Math.Clamp(job.RetryWaitSeconds, 0, 60)} " +
                        $"/MT:{Math.Clamp(job.ThreadCount, 1, 64)} /NP /NFL /NDL /NJH",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        using var process = new Process { StartInfo = psi };
        process.OutputDataReceived += (_, e) => { if (!string.IsNullOrWhiteSpace(e.Data)) log?.Invoke($"[ARCHIVE] {e.Data.Trim()}"); };
        process.ErrorDataReceived += (_, e) => { if (!string.IsNullOrWhiteSpace(e.Data)) log?.Invoke($"[ARCHIVE] [STDERR] {e.Data.Trim()}"); };

        try
        {
            process.Start();
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            await process.WaitForExitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            try { if (!process.HasExited) process.Kill(true); } catch { }
            // Remove the partial archive so it is never mistaken for a complete one
            TryDelete(archivePath, log);
            throw;
        }
        catch (Exception ex)
        {
            log?.Invoke($"[ARCHIVE] Failed: {ex.Message}");
            TryDelete(archivePath, log);
            return false;
        }

        // Robocopy: exit codes >= 8 indicate failure
        if (process.ExitCode >= 8)
        {
            log?.Invoke($"[ARCHIVE] Archive copy failed (exit code {process.ExitCode}).");
            TryDelete(archivePath, log);
            return false;
        }

        log?.Invoke("[ARCHIVE] Previous backup preserved.");
        return true;
    }

    /// <summary>Deletes the oldest archive folders beyond <paramref name="keepCount"/>.</summary>
    public static void Prune(BackupJob job, int keepCount, Action<string>? log)
    {
        var parts = SplitDestination(job.DestinationPath);
        if (parts == null || !Directory.Exists(parts.Value.Parent)) return;

        // Strict match so unrelated folders are never touched
        var regex = new Regex(
            $@"^{Regex.Escape(parts.Value.Name)}_(\d{{4}}-\d{{2}}-\d{{2}})(_\d{{4,6}}(_\d+)?)?$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        var archives = new List<(string Path, DateTime Date, string Suffix)>();
        try
        {
            foreach (var dir in Directory.EnumerateDirectories(parts.Value.Parent))
            {
                var m = regex.Match(Path.GetFileName(dir));
                if (!m.Success) continue;
                if (!DateTime.TryParseExact(m.Groups[1].Value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)) continue;
                archives.Add((dir, date, m.Groups[2].Value));
            }
        }
        catch (Exception ex)
        {
            log?.Invoke($"[ARCHIVE] Could not scan for old archives: {ex.Message}");
            return;
        }

        // Newest first: by date, then by time suffix, then by iteration counter.
        // M6: the iteration counter must compare NUMERICALLY. Ordinal string sort placed
        // "_103045_10" before "_103045_2" ('1' < '2'), so with 10+ same-day archives the
        // prune could delete the NEWEST iteration instead of the oldest. The time portion
        // (HHmm/HHmmss, zero-padded fixed width) is safe to compare ordinally; only the
        // trailing iteration counter needs numeric parsing.
        var ordered = archives
            .Select(a =>
            {
                var (time, iteration) = ParseArchiveSuffix(a.Suffix);
                return (a.Path, a.Date, Time: time, Iteration: iteration);
            })
            .OrderByDescending(x => x.Date)
            .ThenByDescending(x => x.Time, StringComparer.Ordinal)
            .ThenByDescending(x => x.Iteration)
            .ToList();

        foreach (var old in ordered.Skip(keepCount))
        {
            log?.Invoke($"[ARCHIVE] Removing old archive (keeping {keepCount}): {old.Path}");
            TryDelete(old.Path, log);
        }
    }

    /// <summary>
    /// Splits an archive folder's time suffix into its time part and iteration counter.
    /// Suffix shapes (leading underscore included, as captured by the Prune regex):
    /// "" (plain date), "_HHmm", "_HHmmss", or "_HHmmss_i". Returns (time, iteration);
    /// iteration is 0 when absent. The time part is compared ordinally by the caller; the
    /// iteration is parsed to an int so "_10" correctly ranks after "_2" (M6).
    /// </summary>
    private static (string Time, int Iteration) ParseArchiveSuffix(string suffix)
    {
        if (string.IsNullOrEmpty(suffix))
            return (string.Empty, 0);

        var body = suffix.TrimStart('_');
        var split = body.IndexOf('_');
        if (split < 0)
            return (body, 0); // _HHmm or _HHmmss, no iteration counter

        var time = body.Substring(0, split);
        var iterText = body.Substring(split + 1);
        var iteration = int.TryParse(iterText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ? parsed : 0;
        return (time, iteration);
    }

    private static void TryDelete(string path, Action<string>? log)
    {
        try
        {
            if (!Directory.Exists(path)) return;
            foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
            {
                try { File.SetAttributes(file, FileAttributes.Normal); } catch { }
            }
            Directory.Delete(path, recursive: true);
        }
        catch (Exception ex)
        {
            log?.Invoke($"[ARCHIVE] Could not delete '{path}': {ex.Message}");
        }
    }
}
