using System.Security.Principal;

namespace FopherSync.Core.Security;

public static class ElevationHelper
{
    // L1 (fophersync-review-remediation): the undocumented/deprecated IsUserAnAdmin
    // shell32 P/Invoke is replaced with the supported WindowsPrincipal check - the
    // same API the packaging scripts use. IsElevated()'s signature, Windows guard,
    // and fail-closed behavior are unchanged for all callers (GUI, engine, scheduler).
    public static bool IsElevated()
    {
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            using WindowsIdentity identity = WindowsIdentity.GetCurrent();
            WindowsPrincipal principal = new WindowsPrincipal(identity);
            return principal.IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }
}
