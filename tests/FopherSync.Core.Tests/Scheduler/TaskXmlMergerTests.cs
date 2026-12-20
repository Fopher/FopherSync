using System.Xml.Linq;
using FopherSync.Scheduler;

namespace FopherSync.Core.Tests;

// H4(ii): pure XML merge that replaces the old blind /Create /F. These tests assert the
// merger updates trigger/action/settings, PRESERVES RunLevel and unknown elements, and
// fails loudly (InvalidDataException) on unexpected structure instead of forking a task.
// No real Task Scheduler is touched: everything is string-in/string-out.
public class TaskXmlMergerTests
{
    private static readonly XNamespace TaskNs = "http://schemas.microsoft.com/windows/2004/02/mit/task";

    // Realistic schtasks /Query /XML shape. RunLevel starts at LeastPrivilege. Settings
    // contains every element the merger manages (so in-place updates are exercised) plus
    // MultipleInstancesPolicy, which must be preserved untouched.
    private const string Fixture =
@"<?xml version=""1.0"" encoding=""UTF-16""?>
<Task version=""1.2"" xmlns=""http://schemas.microsoft.com/windows/2004/02/mit/task"">
  <RegistrationInfo>
    <Author>FopherSync Registrar</Author>
  </RegistrationInfo>
  <Triggers>
    <CalendarTrigger>
      <StartBoundary>2020-01-01T01:00:00</StartBoundary>
      <Enabled>true</Enabled>
    </CalendarTrigger>
  </Triggers>
  <Principals>
    <Principal id=""Author"">
      <RunLevel>LeastPrivilege</RunLevel>
      <LogonType>Interactive</LogonType>
    </Principal>
  </Principals>
  <Settings>
    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
    <DisallowStartIfOnBatteries>true</DisallowStartIfOnBatteries>
    <StopIfGoingOnBatteries>true</StopIfGoingOnBatteries>
    <StartWhenAvailable>false</StartWhenAvailable>
    <WakeToRun>false</WakeToRun>
    <ExecutionTimeLimit>PT72H</ExecutionTimeLimit>
  </Settings>
  <Actions Context=""Author"">
    <Exec>
      <Command>C:\Old\Path.exe</Command>
      <Arguments>--old</Arguments>
    </Exec>
  </Actions>
</Task>";

    private static XElement Find(XDocument doc, string localName) =>
        doc.Root!.Descendants().First(e => e.Name.LocalName == localName);

    private static string Value(XDocument doc, string localName) => Find(doc, localName).Value;

    [Fact]
    public void Merge_UpdatesTriggerTimeToTodayAtRequestedTime()
    {
        var result = TaskXmlMerger.Merge(Fixture, "03:30", @"C:\New\FopherSync.exe", false, false);
        var doc = XDocument.Parse(result);

        var sb = DateTime.Parse(Value(doc, "StartBoundary"));
        Assert.Equal(3, sb.Hour);
        Assert.Equal(30, sb.Minute);
        Assert.Equal(0, sb.Second);
        Assert.Equal(DateTime.Today, sb.Date);
    }

    [Fact]
    public void Merge_UpdatesExecCommandAndArguments()
    {
        var result = TaskXmlMerger.Merge(Fixture, "03:30", @"C:\New\FopherSync.exe", false, false);
        var doc = XDocument.Parse(result);

        Assert.Equal(@"C:\New\FopherSync.exe", Value(doc, "Command"));
        Assert.Equal("--run-all-scheduled", Value(doc, "Arguments"));
    }

    [Fact]
    public void Merge_ClampsSettingsToAppPolicy()
    {
        var result = TaskXmlMerger.Merge(Fixture, "03:30", @"C:\New\FopherSync.exe", false, false);
        var doc = XDocument.Parse(result);

        // StartWhenAvailable is ALWAYS true (AGENTS.md invariant), even though fixture had false.
        Assert.Equal("true", Value(doc, "StartWhenAvailable"));
        Assert.Equal("false", Value(doc, "DisallowStartIfOnBatteries"));
        Assert.Equal("false", Value(doc, "StopIfGoingOnBatteries"));
        Assert.Equal("PT12H", Value(doc, "ExecutionTimeLimit"));
    }

    [Fact]
    public void Merge_SetsWakeToRunFromSetting_InPlace()
    {
        // Fixture Settings contains <WakeToRun>false</WakeToRun>; the merger updates it
        // in place from the user setting (never appends, never reorders).
        var off = XDocument.Parse(TaskXmlMerger.Merge(Fixture, "03:30", @"C:\x.exe", false, false));
        Assert.Equal("false", Value(off, "WakeToRun"));

        var on = XDocument.Parse(TaskXmlMerger.Merge(Fixture, "03:30", @"C:\x.exe", false, true));
        Assert.Equal("true", Value(on, "WakeToRun"));
    }

    [Fact]
    public void Merge_RichSettingsBlock_UpdatesInPlace_PreservesOrderAndUnmanagedElements()
    {
        // A realistic full Settings block (the shape schtasks /Query /XML returns). The
        // merger must update only the elements it manages, in place, leaving the schema
        // element order and every unmanaged element untouched. Appending a missing element
        // at the end could violate the order-sensitive sequence and make /Create /XML reject
        // the file, so the merger never appends (see SetChildValue).
        var rich =
@"<?xml version=""1.0"" encoding=""UTF-16""?>
<Task version=""1.2"" xmlns=""http://schemas.microsoft.com/windows/2004/02/mit/task"">
  <Triggers>
    <CalendarTrigger>
      <StartBoundary>2020-01-01T01:00:00</StartBoundary>
      <Enabled>true</Enabled>
    </CalendarTrigger>
  </Triggers>
  <Principals>
    <Principal id=""Author"">
      <RunLevel>HighestAvailable</RunLevel>
      <LogonType>Interactive</LogonType>
    </Principal>
  </Principals>
  <Settings>
    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
    <DisallowStartIfOnBatteries>true</DisallowStartIfOnBatteries>
    <StopIfGoingOnBatteries>true</StopIfGoingOnBatteries>
    <AllowHardTerminate>true</AllowHardTerminate>
    <StartWhenAvailable>false</StartWhenAvailable>
    <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>
    <IdleSettings>
      <StopOnIdleEnd>true</StopOnIdleEnd>
      <RestartOnInterval>false</RestartOnInterval>
    </IdleSettings>
    <AllowStartOnDemand>true</AllowStartOnDemand>
    <Enabled>true</Enabled>
    <Hidden>false</Hidden>
    <RunOnlyIfIdle>false</RunOnlyIfIdle>
    <WakeToRun>false</WakeToRun>
    <ExecutionTimeLimit>PT72H</ExecutionTimeLimit>
    <RestartOnFailure>
      <Interval>PT1M</Interval>
      <Count>3</Count>
    </RestartOnFailure>
    <Priority>7</Priority>
  </Settings>
  <Actions Context=""Author"">
    <Exec>
      <Command>C:\Old\Path.exe</Command>
      <Arguments>--old</Arguments>
    </Exec>
  </Actions>
</Task>";

        var settingsBefore = Find(XDocument.Parse(rich), "Settings");
        var orderBefore = settingsBefore.Elements().Select(e => e.Name.LocalName).ToList();

        var result = TaskXmlMerger.Merge(rich, "03:30", @"C:\New\FopherSync.exe", false, true);
        var doc = XDocument.Parse(result);
        var settingsAfter = Find(doc, "Settings");

        // Managed elements updated in place.
        Assert.Equal("true", Value(doc, "StartWhenAvailable"));            // clamp
        Assert.Equal("true", Value(doc, "WakeToRun"));                     // from setting
        Assert.Equal("false", Value(doc, "DisallowStartIfOnBatteries"));
        Assert.Equal("false", Value(doc, "StopIfGoingOnBatteries"));
        Assert.Equal("PT12H", Value(doc, "ExecutionTimeLimit"));

        // Unmanaged elements preserved untouched.
        Assert.Equal("IgnoreNew", Value(doc, "MultipleInstancesPolicy"));
        Assert.Equal("true", Value(doc, "AllowHardTerminate"));
        Assert.Equal("false", Value(doc, "RunOnlyIfNetworkAvailable"));
        Assert.Equal("true", Value(doc, "AllowStartOnDemand"));
        Assert.Equal("false", Value(doc, "Hidden"));
        Assert.Equal("false", Value(doc, "RunOnlyIfIdle"));
        Assert.Equal("7", Value(doc, "Priority"));
        Assert.Equal("3", Value(doc, "Count"));                            // RestartOnFailure
        Assert.Equal("true", Value(doc, "StopOnIdleEnd"));                  // IdleSettings

        // In-place updates keep the task namespace and never reorder or append.
        var swa = settingsAfter.Elements().First(e => e.Name.LocalName == "StartWhenAvailable");
        Assert.Equal(TaskNs.NamespaceName, swa.Name.NamespaceName);
        var orderAfter = settingsAfter.Elements().Select(e => e.Name.LocalName).ToList();
        Assert.Equal(orderBefore, orderAfter);
    }

    [Fact]
    public void Merge_NeverDowngradesRunLevel_WhenAdminNotRequired()
    {
        // Already-elevated task + requireHighest=false must stay HighestAvailable.
        var elevated = Fixture.Replace("<RunLevel>LeastPrivilege</RunLevel>", "<RunLevel>HighestAvailable</RunLevel>");
        var result = TaskXmlMerger.Merge(elevated, "03:30", @"C:\x.exe", false, false);
        Assert.Equal("HighestAvailable", Value(XDocument.Parse(result), "RunLevel"));

        // Non-elevated + requireHighest=false stays untouched (no upgrade either).
        var result2 = TaskXmlMerger.Merge(Fixture, "03:30", @"C:\x.exe", false, false);
        Assert.Equal("LeastPrivilege", Value(XDocument.Parse(result2), "RunLevel"));
    }

    [Fact]
    public void Merge_UpgradesRunLevel_WhenAdminRequired()
    {
        var result = TaskXmlMerger.Merge(Fixture, "03:30", @"C:\x.exe", true, false);
        Assert.Equal("HighestAvailable", Value(XDocument.Parse(result), "RunLevel"));
    }

    [Fact]
    public void Merge_Throws_WhenRunLevelMissingAndAdminRequired()
    {
        // requireHighest=true but no RunLevel element to upgrade: the task would run
        // un-elevated and /B jobs would fail at runtime, so the merger fails loudly
        // instead of reporting a success that cannot honor the privilege requirement.
        var xml = RemoveElement(Fixture, "RunLevel");
        Assert.Throws<InvalidDataException>(() => TaskXmlMerger.Merge(xml, "03:30", @"C:\x.exe", true, false));
    }

    [Fact]
    public void Merge_DoesNotThrow_WhenRunLevelMissingAndAdminNotRequired()
    {
        // Contrast: without the admin requirement a missing RunLevel is simply left alone.
        var xml = RemoveElement(Fixture, "RunLevel");
        var result = TaskXmlMerger.Merge(xml, "03:30", @"C:\x.exe", false, false);
        Assert.Equal("Task", XDocument.Parse(result).Root!.Name.LocalName);
    }

    [Fact]
    public void Merge_PreservesUnknownElements()
    {
        var result = TaskXmlMerger.Merge(Fixture, "03:30", @"C:\x.exe", false, false);
        var doc = XDocument.Parse(result);

        Assert.Equal("FopherSync Registrar", Value(doc, "Author"));
        Assert.Equal("IgnoreNew", Value(doc, "MultipleInstancesPolicy"));
        Assert.Equal("Interactive", Value(doc, "LogonType"));
    }

    [Fact]
    public void Merge_NormalizesDeclarationToUtf16()
    {
        // Input declared as UTF-8; schtasks' native task-XML encoding is utf-16.
        var utf8 = Fixture.Replace("UTF-16", "UTF-8");
        var result = TaskXmlMerger.Merge(utf8, "03:30", @"C:\x.exe", false, false);

        // The declaration must be normalized to utf-16 in the emitted string.
        Assert.Contains("utf-16", result);
        var doc = XDocument.Parse(result);
        Assert.Equal("utf-16", doc.Declaration!.Encoding);
    }

    [Fact]
    public void Merge_OutputIsParseableXml()
    {
        var result = TaskXmlMerger.Merge(Fixture, "03:30", @"C:\x.exe", false, false);
        var doc = XDocument.Parse(result);
        Assert.Equal("Task", doc.Root!.Name.LocalName);
    }

    [Theory]
    [InlineData("", "03:30", @"C:\x.exe")]
    [InlineData("   ", "03:30", @"C:\x.exe")]
    [InlineData(Fixture, "not-a-time", @"C:\x.exe")]
    [InlineData(Fixture, "03:30", "")]
    public void Merge_Throws_OnEmptyOrInvalidInputs(string xml, string time, string exe)
    {
        Assert.Throws<InvalidDataException>(() => TaskXmlMerger.Merge(xml, time, exe, false, false));
    }

    // Removes an element by local name from the fixture XML (parse, remove, re-serialize).
    // Line-ending and whitespace agnostic; used to build "missing structure" inputs.
    private static string RemoveElement(string xml, string localName)
    {
        var doc = XDocument.Parse(xml);
        doc.Root!.Descendants().First(e => e.Name.LocalName == localName).Remove();
        return doc.ToString();
    }

    [Fact]
    public void Merge_Throws_WhenStartBoundaryMissing()
    {
        var xml = RemoveElement(Fixture, "StartBoundary");
        Assert.Throws<InvalidDataException>(() => TaskXmlMerger.Merge(xml, "03:30", @"C:\x.exe", false, false));
    }

    [Fact]
    public void Merge_Throws_WhenExecMissing()
    {
        var xml = RemoveElement(Fixture, "Exec");
        Assert.Throws<InvalidDataException>(() => TaskXmlMerger.Merge(xml, "03:30", @"C:\x.exe", false, false));
    }

    [Fact]
    public void Merge_Throws_WhenSettingsMissing()
    {
        var xml = RemoveElement(Fixture, "Settings");
        Assert.Throws<InvalidDataException>(() => TaskXmlMerger.Merge(xml, "03:30", @"C:\x.exe", false, false));
    }
}