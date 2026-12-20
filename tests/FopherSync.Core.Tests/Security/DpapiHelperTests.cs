using FopherSync.Core.Security;

namespace FopherSync.Core.Tests;

// Tests for the DPAPI protection contract (H1 fail-closed behavior + round-trips).
// NOTE: the throw path (CryptProtectData returning false) cannot be forced in a unit
// test on a healthy Windows profile; it is verified by code review. These tests pin
// the observable contract: empty stays empty, already-protected values pass through
// unchanged, plain text round-trips under the "DPAPI:" prefix, and legacy plain text
// passes through Unprotect unchanged.
public class DpapiHelperTests
{
    [Fact]
    public void Protect_Empty_ReturnsEmpty()
    {
        Assert.Equal("", DpapiHelper.Protect(""));
    }

    [Fact]
    public void Protect_AlreadyProtected_ReturnsUnchanged()
    {
        var alreadyProtected = DpapiHelper.Prefix + "some-base64";
        Assert.Equal(alreadyProtected, DpapiHelper.Protect(alreadyProtected));
    }

    [Fact]
    public void Protect_ProtectsPlainSecret_AndUnprotectRoundTrips()
    {
        var secret = "hunter2-super-secret-" + Guid.NewGuid().ToString("N");

        var protectedValue = DpapiHelper.Protect(secret);

        Assert.StartsWith(DpapiHelper.Prefix, protectedValue);
        Assert.NotEqual(secret, protectedValue);
        Assert.Equal(secret, DpapiHelper.Unprotect(protectedValue));
    }

    [Fact]
    public void Protect_IsIdempotent()
    {
        var secret = "idempotence-check-" + Guid.NewGuid().ToString("N");

        var first = DpapiHelper.Protect(secret);
        var second = DpapiHelper.Protect(first);

        Assert.Equal(first, second);
        Assert.Equal(secret, DpapiHelper.Unprotect(second));
    }

    [Fact]
    public void Unprotect_LegacyPlainText_ReturnsUnchanged()
    {
        // Legacy files (pre-DPAPI) hold plain secrets; Unprotect must pass them through
        // so existing installations keep working (and migration can protect them later).
        var legacy = "https://discord.com/api/webhooks/legacy-plain";
        Assert.Equal(legacy, DpapiHelper.Unprotect(legacy));
    }

    [Fact]
    public void Unprotect_Empty_ReturnsEmpty()
    {
        Assert.Equal("", DpapiHelper.Unprotect(""));
    }

    [Fact]
    public void Unprotect_PrefixedButInvalidBase64_ReturnsUnchanged()
    {
        // Documented existing behavior: a "DPAPI:" value that is not valid base64
        // cannot be decoded, so the raw value is returned instead of throwing.
        var broken = DpapiHelper.Prefix + "not-valid-base64!!!";
        Assert.Equal(broken, DpapiHelper.Unprotect(broken));
    }

    [Fact]
    public void Protect_SecretWithUnicode_RoundTrips()
    {
        var secret = "p4sswörd-ünicode-✓-" + Guid.NewGuid().ToString("N");

        var round = DpapiHelper.Unprotect(DpapiHelper.Protect(secret));

        Assert.Equal(secret, round);
    }
}