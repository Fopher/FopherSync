using System.Diagnostics;
using FopherSync.Core.Services;
using Xunit;

namespace FopherSync.Core.Tests;

/// <summary>
/// M7 (finding H6): the WinRM credential env-block handoff and the psshutdown download pin.
/// No network and no real remote commands here - only the pure builders/verifiers.
/// </summary>
public class WakeOnLanSecurityTests
{
    [Fact]
    public void BuildWinRmCredentialPart_UsesEnvReferences_NeverThePassword()
    {
        // A password with quotes, dollar signs and backticks - everything that used to need
        // (and could get wrong) inline escaping inside the -Command string.
        var part = WakeOnLanService.BuildWinRmCredentialPart("SERVER\\admin", "S3cr3t-Pass'\"$word`tick");

        Assert.Contains("$env:FOPHERSYNC_SRV_PASS", part, StringComparison.Ordinal);
        Assert.Contains("$env:FOPHERSYNC_SRV_USER", part, StringComparison.Ordinal);
        Assert.DoesNotContain("S3cr3t", part, StringComparison.Ordinal);
        Assert.Contains("ConvertTo-SecureString", part, StringComparison.Ordinal);
        Assert.Contains("PSCredential", part, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildWinRmCredentialPart_NoUsername_ReturnsEmpty()
    {
        Assert.Equal("", WakeOnLanService.BuildWinRmCredentialPart("", "pw"));
        Assert.Equal("", WakeOnLanService.BuildWinRmCredentialPart("   ", "pw"));
    }

    [Fact]
    public void ApplyCredentialEnv_PutsCredentialsInTheEnvironmentBlock()
    {
        var psi = new ProcessStartInfo { FileName = "powershell.exe" };
        WakeOnLanService.ApplyCredentialEnv(psi, "admin", "p@ss'\"$var`tick");

        Assert.Equal("admin", psi.EnvironmentVariables["FOPHERSYNC_SRV_USER"]);
        Assert.Equal("p@ss'\"$var`tick", psi.EnvironmentVariables["FOPHERSYNC_SRV_PASS"]);
    }

    [Fact]
    public void ApplyCredentialEnv_NoUsername_SetsNothing()
    {
        var psi = new ProcessStartInfo { FileName = "powershell.exe" };
        WakeOnLanService.ApplyCredentialEnv(psi, "", "pw");

        Assert.False(psi.EnvironmentVariables.ContainsKey("FOPHERSYNC_SRV_USER"));
        Assert.False(psi.EnvironmentVariables.ContainsKey("FOPHERSYNC_SRV_PASS"));
    }

    [Fact]
    public void EnvVarNames_ArePinnedContract()
    {
        // The child-side $env: references in BuildWinRmCredentialPart and the caller-side
        // ApplyCredentialEnv keys must stay in sync; pin the names as the contract.
        Assert.Equal("FOPHERSYNC_SRV_USER", WakeOnLanService.EnvUserVar);
        Assert.Equal("FOPHERSYNC_SRV_PASS", WakeOnLanService.EnvPassVar);
    }

    [Fact]
    public void ComputeSha256Hex_StandardVector_AndPinShape()
    {
        // Standard test vector: SHA-256("abc") through the ACTUAL production helper, so a
        // verifier that always returned false could not pass (@skeptic F3 de-tautology).
        var abc = new byte[] { 97, 98, 99 };
        Assert.Equal("BA7816BF8F01CFEA414140DE5DAE2223B00361A396177A9CB410FF61F20015AD",
            WakeOnLanService.ComputeSha256Hex(abc));

        Assert.False(WakeOnLanService.VerifyPsShutdownHash(abc)); // "abc" is not the pin
        Assert.Equal(64, WakeOnLanService.PsShutdownSha256.Length); // hex digest length
        Assert.DoesNotContain("-", WakeOnLanService.PsShutdownSha256); // no separators
    }
}
