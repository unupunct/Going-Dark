using System.Security.Principal;

namespace GoingDark.Core;

public static class Elevation
{
    private static readonly Lazy<bool> _elevated = new(() =>
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            var principal = new WindowsPrincipal(identity);
            return principal.IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    });

    public static bool IsElevated => _elevated.Value;
}

public static class BuildInfo
{
    public const string Version = "1.0.0";
    public const string Title = "GOING DARK";
    public const string Subtitle = "RGB CONTROL SYSTEM";
}
