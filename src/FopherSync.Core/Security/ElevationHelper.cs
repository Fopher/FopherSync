using System.Runtime.InteropServices;

namespace FopherSync.Core.Security;

public static class ElevationHelper
{
    [DllImport("shell32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsUserAnAdmin();

    public static bool IsElevated()
    {
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            return IsUserAnAdmin();
        }
        catch
        {
            return false;
        }
    }
}
