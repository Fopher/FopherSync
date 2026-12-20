using System.Xml;
using System.Xml.Linq;

namespace FopherSync.Scheduler;

/// <summary>
/// H4(ii): merges the desired runtime settings into an existing scheduled-task XML
/// document (as returned by `schtasks /Query /TN ... /XML`). This replaces the old
/// blind `/Create /F`, which wiped rich task definitions such as the registrar .bat's
/// `-RunLevel Highest`.
///
/// Pure string-in/string-out: the caller handles the UTF-16 encoding at the schtasks
/// boundary. Missing expected structure throws InvalidDataException so the caller can
/// fail loudly instead of forking a parallel task.
/// </summary>
public static class TaskXmlMerger
{
    /// <summary>
    /// Merges trigger time, action, and app-policy settings into the existing task XML.
    /// Updated in place: StartBoundary (today's date at the requested local time), Exec
    /// Command/Arguments, StartWhenAvailable (always true, AGENTS.md invariant),
    /// WakeToRun (from user settings), battery flags (off), ExecutionTimeLimit (PT12H).
    /// Preserved: RunLevel (upgraded to HighestAvailable only when required, never
    /// downgraded), RegistrationInfo, and every other unknown element.
    /// The XML declaration is normalized to utf-16 (schtasks' native encoding).
    ///
    /// Only elements that already exist are updated; nothing is appended, because the
    /// task-XML schema is an order-sensitive sequence and a mis-ordered element would make
    /// /Create /XML reject the file. If requireHighestPrivileges is set but the task has no
    /// RunLevel element to upgrade, this throws rather than let /B jobs run un-elevated.
    /// </summary>
    public static string Merge(string existingXml, string triggerTime, string executablePath, bool requireHighestPrivileges, bool wakeToRun)
    {
        if (string.IsNullOrWhiteSpace(existingXml))
            throw new InvalidDataException("The existing task XML is empty; cannot merge.");
        if (!TimeSpan.TryParse(triggerTime, out _))
            throw new InvalidDataException($"Invalid trigger time '{triggerTime}'; expected HH:mm.");
        if (string.IsNullOrWhiteSpace(executablePath))
            throw new InvalidDataException("The executable path is empty; cannot merge.");

        var doc = XDocument.Parse(existingXml);
        var root = doc.Root ?? throw new InvalidDataException("The task XML has no root element.");

        // 1. Daily trigger: point StartBoundary at today's date with the requested time.
        var startBoundary = FirstDescendant(root, "StartBoundary");
        if (startBoundary == null)
            throw new InvalidDataException("The task XML has no StartBoundary trigger; refusing to guess the trigger structure.");
        startBoundary.SetValue(DateTime.Today.ToString("yyyy-MM-dd") + "T" + triggerTime.Trim() + ":00");

        // 2. Action: point at this executable with the headless scheduled-run argument.
        var exec = FirstDescendant(root, "Exec");
        if (exec == null)
            throw new InvalidDataException("The task XML has no Exec action; refusing to guess the action structure.");
        SetChildValue(exec, "Command", executablePath);
        SetChildValue(exec, "Arguments", "--run-all-scheduled");

        // 3. RunLevel: preserve the existing value; upgrade only when this sync requires
        //    admin. Never downgrade (the registrar .bat may have set it deliberately).
        var runLevel = FirstDescendant(root, "RunLevel");
        if (requireHighestPrivileges)
        {
            if (runLevel == null)
                throw new InvalidDataException("This sync requires 'Run with highest privileges' (a scheduled job uses Backup Mode / NTFS permissions), but the existing task definition has no RunLevel element to upgrade, so it would run un-elevated and those jobs would fail. Re-register the task so it runs with highest privileges (for example with 'Run Once Only - Enable Task Scheduler Backups.bat').");
            runLevel.SetValue("HighestAvailable");
        }

        // 4. Settings: apply app policy. In-place updates only (see SetChildValue): a
        //    missing element is left to Task Scheduler's default rather than appended,
        //    because the schema is an order-sensitive sequence.
        var settings = FirstDescendant(root, "Settings");
        if (settings == null)
            throw new InvalidDataException("The task XML has no Settings element; refusing to guess the settings structure.");
        SetChildValue(settings, "StartWhenAvailable", "true"); // AGENTS.md invariant: always true
        SetChildValue(settings, "WakeToRun", wakeToRun ? "true" : "false");
        SetChildValue(settings, "DisallowStartIfOnBatteries", "false");
        SetChildValue(settings, "StopIfGoingOnBatteries", "false");
        SetChildValue(settings, "ExecutionTimeLimit", "PT12H");

        // 5. Normalize the declaration to utf-16 (schtasks native task-XML encoding).
        if (doc.Declaration != null)
            doc.Declaration.Encoding = "utf-16";

        return doc.Declaration != null
            ? doc.Declaration.ToString() + Environment.NewLine + doc.ToString()
            : doc.ToString();
    }

    private static XElement? FirstDescendant(XElement root, string localName)
    {
        return root.Descendants().FirstOrDefault(e => e.Name.LocalName == localName);
    }

    private static void SetChildValue(XElement parent, string localName, string value)
    {
        // Update the child in place when it exists; never append a missing one. Task
        // Scheduler's task-XML schema is an order-sensitive sequence, so appending at the
        // end could place an element out of schema order and make /Create /XML reject the
        // whole file. Real task definitions (schtasks /Query /XML) always contain every
        // element this merger manages, so in-place updates cover all real cases; a missing
        // element means an unusual/hand-edited task and is left to Task Scheduler's default.
        var child = parent.Elements().FirstOrDefault(e => e.Name.LocalName == localName);
        child?.SetValue(value);
    }
}