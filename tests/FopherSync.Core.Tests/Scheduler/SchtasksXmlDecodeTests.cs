using System.Text;
using System.Xml.Linq;
using FopherSync.Scheduler;

namespace FopherSync.Core.Tests;

// Encoding-boundary fix (2026-12-27): schtasks /Query /XML emits UTF-8 bytes on current
// Windows even though the declaration says UTF-16, so a blind UTF-16 decode corrupted
// the first character and the merge failed with "Data at the root level is invalid.
// Line 1, position 1." These tests pin the byte decoder (TaskSchedulerService) and the
// corrupted-input guard in TaskXmlMerger.
public class SchtasksXmlDecodeTests
{
    // Realistic schtasks /Query /XML shape whose declaration says UTF-16 while the
    // bytes on the wire are UTF-8 (the exact mismatch schtasks produces).
    private const string Fixture =
@"<?xml version=""1.0"" encoding=""UTF-16""?>
<Task version=""1.2"" xmlns=""http://schemas.microsoft.com/windows/2004/02/mit/task"">
  <Triggers>
    <CalendarTrigger>
      <StartBoundary>2020-01-01T01:00:00</StartBoundary>
    </CalendarTrigger>
  </Triggers>
  <Settings>
    <StartWhenAvailable>false</StartWhenAvailable>
    <WakeToRun>false</WakeToRun>
  </Settings>
  <Actions Context=""Author"">
    <Exec>
      <Command>C:\Old\Path.exe</Command>
      <Arguments>--old</Arguments>
    </Exec>
  </Actions>
</Task>";

    private static byte[] Utf8(string s) => new UTF8Encoding(false).GetBytes(s);

    private static byte[] WithPrefix(byte[] prefix, byte[] body)
    {
        var result = new byte[prefix.Length + body.Length];
        Buffer.BlockCopy(prefix, 0, result, 0, prefix.Length);
        Buffer.BlockCopy(body, 0, result, prefix.Length, body.Length);
        return result;
    }

    [Fact]
    public void Utf8Bytes_WithUtf16Declaration_DecodeAndParse()
    {
        // The real-world failure mode: UTF-8 bytes, UTF-16 declaration.
        var decoded = TaskSchedulerService.DecodeSchtasksXmlBytes(Utf8(Fixture));
        var doc = XDocument.Parse(decoded);
        Assert.Equal("Task", doc.Root!.Name.LocalName);
    }

    [Fact]
    public void Utf8WithBom_Decodes()
    {
        var decoded = TaskSchedulerService.DecodeSchtasksXmlBytes(
            WithPrefix(new byte[] { 0xEF, 0xBB, 0xBF }, Utf8(Fixture)));
        Assert.StartsWith("<?xml", decoded);
        Assert.Equal("Task", XDocument.Parse(decoded).Root!.Name.LocalName);
    }

    [Fact]
    public void Utf16Le_WithBom_Decodes()
    {
        var bytes = WithPrefix(new byte[] { 0xFF, 0xFE }, Encoding.Unicode.GetBytes(Fixture));
        var decoded = TaskSchedulerService.DecodeSchtasksXmlBytes(bytes);
        Assert.Equal("Task", XDocument.Parse(decoded).Root!.Name.LocalName);
    }

    [Fact]
    public void Utf16Le_WithoutBom_Decodes_ViaNulPattern()
    {
        var decoded = TaskSchedulerService.DecodeSchtasksXmlBytes(Encoding.Unicode.GetBytes(Fixture));
        Assert.Equal("Task", XDocument.Parse(decoded).Root!.Name.LocalName);
    }

    [Fact]
    public void Utf16Be_WithBom_Decodes()
    {
        var bytes = WithPrefix(new byte[] { 0xFE, 0xFF }, Encoding.BigEndianUnicode.GetBytes(Fixture));
        var decoded = TaskSchedulerService.DecodeSchtasksXmlBytes(bytes);
        Assert.Equal("Task", XDocument.Parse(decoded).Root!.Name.LocalName);
    }

    [Fact]
    public void EmptyOrNull_ThrowsInvalidData()
    {
        Assert.Throws<InvalidDataException>(() => TaskSchedulerService.DecodeSchtasksXmlBytes(Array.Empty<byte>()));
        Assert.Throws<InvalidDataException>(() => TaskSchedulerService.DecodeSchtasksXmlBytes(null!));
    }

    [Fact]
    public void InvalidUtf8Bytes_ThrowsInvalidData()
    {
        // 0x80 is a continuation byte with no leading byte: strict UTF-8 must reject it.
        var bytes = new byte[] { 0x3C, 0x80, 0x3E };
        Assert.Throws<InvalidDataException>(() => TaskSchedulerService.DecodeSchtasksXmlBytes(bytes));
    }

    [Fact]
    public void NonAsciiPath_RoundTrips_ThroughDecodeAndMerge()
    {
        const string nonAsciiPath = @"C:\Backup\Ünïcodé\FopherSync.exe";
        var fixtureWithNonAscii = Fixture.Replace(@"C:\Old\Path.exe", nonAsciiPath);
        var decoded = TaskSchedulerService.DecodeSchtasksXmlBytes(Utf8(fixtureWithNonAscii));

        var merged = TaskXmlMerger.Merge(decoded, "03:30", nonAsciiPath, false, false);
        var doc = XDocument.Parse(merged);
        var command = doc.Root!.Descendants().First(e => e.Name.LocalName == "Command").Value;
        Assert.Equal(nonAsciiPath, command);
    }

    [Fact]
    public void Merge_NonXmlFirstChar_ThrowsInvalidData()
    {
        Assert.Throws<InvalidDataException>(() =>
            TaskXmlMerger.Merge("ERROR: Access is denied.", "03:30", @"C:\x.exe", false, false));
    }

    [Fact]
    public void Merge_ControlCharacters_ThrowsInvalidData()
    {
        Assert.Throws<InvalidDataException>(() =>
            TaskXmlMerger.Merge(Fixture.Replace("<Task ", "<Task\0 "), "03:30", @"C:\x.exe", false, false));
    }

    [Fact]
    public void Merge_MalformedXml_ThrowsInvalidData_NotXmlException()
    {
        // A raw XmlException must never leak; the guard wraps it as InvalidDataException.
        Assert.Throws<InvalidDataException>(() =>
            TaskXmlMerger.Merge("<Task><Unclosed>", "03:30", @"C:\x.exe", false, false));
    }

    [Fact]
    public void Merge_BomPrefixedFixture_StillMerges()
    {
        var merged = TaskXmlMerger.Merge("\uFEFF" + Fixture, "03:30", @"C:\New\FopherSync.exe", false, false);
        var doc = XDocument.Parse(merged);
        var startBoundary = doc.Root!.Descendants().First(e => e.Name.LocalName == "StartBoundary").Value;
        Assert.EndsWith("T03:30:00", startBoundary);
    }
}
