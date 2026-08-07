namespace GoingDark.Core;

/// <summary>
/// Resolves where GOING DARK keeps its log, settings and saved RGB state.
/// Portable first: a folder next to the executable if that folder is writable,
/// otherwise %LOCALAPPDATA%\GoingDark.
/// </summary>
public static class AppPaths
{
    private static readonly Lazy<string> _dataDir = new(ResolveDataDirectory, isThreadSafe: true);

    /// <summary>Directory the executable actually lives in (single-file safe).</summary>
    public static string ExecutableDirectory
    {
        get
        {
            // AppContext.BaseDirectory points at the self-extract temp folder for single-file
            // builds. Environment.ProcessPath is the real exe location.
            var exe = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(exe))
            {
                var dir = Path.GetDirectoryName(exe);
                if (!string.IsNullOrEmpty(dir)) return dir;
            }
            return AppContext.BaseDirectory;
        }
    }

    public static string ExecutablePath => Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "GOING-DARK.exe");

    public static string DataDirectory => _dataDir.Value;

    public static string LogFile => Path.Combine(DataDirectory, "going-dark.log");
    public static string SettingsFile => Path.Combine(DataDirectory, "going-dark.settings.json");
    public static string StateFile => Path.Combine(DataDirectory, "going-dark.state.json");

    public static bool IsPortableData { get; private set; }

    private static string ResolveDataDirectory()
    {
        var portable = Path.Combine(ExecutableDirectory, "GoingDark.Data");
        if (TryPrepare(portable))
        {
            IsPortableData = true;
            return portable;
        }

        var roaming = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "GoingDark");
        if (TryPrepare(roaming))
        {
            IsPortableData = false;
            return roaming;
        }

        // Last resort - temp. Never throw from a path helper.
        var temp = Path.Combine(Path.GetTempPath(), "GoingDark");
        try { Directory.CreateDirectory(temp); } catch { /* ignored */ }
        IsPortableData = false;
        return temp;
    }

    private static bool TryPrepare(string dir)
    {
        try
        {
            Directory.CreateDirectory(dir);
            var probe = Path.Combine(dir, ".write-probe");
            File.WriteAllText(probe, "1");
            File.Delete(probe);
            return true;
        }
        catch
        {
            return false;
        }
    }
}
