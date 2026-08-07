using System.Diagnostics;
using Microsoft.Win32;
using GoingDark.Core.Diagnostics;

namespace GoingDark.Core.Backends.OpenRgb;

public sealed record OpenRgbInstallation(string ExecutablePath, string Source, string? Version);

/// <summary>
/// Finds an existing OpenRGB installation. GOING DARK never downloads or installs OpenRGB -
/// it only uses one that is already on the machine, and works without it.
/// </summary>
public static class OpenRgbLocator
{
    private const string Src = "OpenRGB";

    public static OpenRgbInstallation? Find()
    {
        foreach (var probe in new Func<OpenRgbInstallation?>[]
                 {
                     FromRunningProcess,
                     FromRegistry,
                     FromWellKnownPaths
                 })
        {
            try
            {
                var found = probe();
                if (found is not null)
                {
                    DiagLog.Debug(Src, $"installation found via {found.Source}: {found.ExecutablePath}");
                    return found;
                }
            }
            catch (Exception ex)
            {
                DiagLog.Debug(Src, $"installation probe failed: {ex.GetType().Name}");
            }
        }
        return null;
    }

    public static bool IsProcessRunning()
    {
        try
        {
            return Process.GetProcessesByName("OpenRGB").Length > 0;
        }
        catch
        {
            return false;
        }
    }

    private static OpenRgbInstallation? FromRunningProcess()
    {
        foreach (var p in Process.GetProcessesByName("OpenRGB"))
        {
            using (p)
            {
                try
                {
                    var path = p.MainModule?.FileName;
                    if (!string.IsNullOrEmpty(path) && File.Exists(path))
                        return new OpenRgbInstallation(path, "running process", FileVersion(path));
                }
                catch
                {
                    // MainModule throws for processes we cannot open - that is fine, it is still running.
                }
            }
        }
        return null;
    }

    private static OpenRgbInstallation? FromRegistry()
    {
        (RegistryHive hive, RegistryView view)[] roots =
        [
            (RegistryHive.LocalMachine, RegistryView.Registry64),
            (RegistryHive.LocalMachine, RegistryView.Registry32),
            (RegistryHive.CurrentUser,  RegistryView.Registry64)
        ];

        foreach (var (hive, view) in roots)
        {
            using var baseKey = RegistryKey.OpenBaseKey(hive, view);
            using var uninstall = baseKey.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall");
            if (uninstall is null) continue;

            foreach (var subName in uninstall.GetSubKeyNames())
            {
                using var sub = uninstall.OpenSubKey(subName);
                var display = sub?.GetValue("DisplayName") as string;
                if (display is null || display.IndexOf("OpenRGB", StringComparison.OrdinalIgnoreCase) < 0)
                    continue;

                var version = sub?.GetValue("DisplayVersion") as string;

                if (sub?.GetValue("InstallLocation") is string loc && !string.IsNullOrWhiteSpace(loc))
                {
                    var exe = Path.Combine(loc, "OpenRGB.exe");
                    if (File.Exists(exe)) return new OpenRgbInstallation(exe, "registry", version ?? FileVersion(exe));
                }

                if (sub?.GetValue("DisplayIcon") is string icon)
                {
                    var exe = icon.Split(',')[0].Trim('"');
                    if (exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && File.Exists(exe))
                        return new OpenRgbInstallation(exe, "registry", version ?? FileVersion(exe));
                }
            }
        }
        return null;
    }

    private static OpenRgbInstallation? FromWellKnownPaths()
    {
        var candidates = new List<string>();

        void Add(string? root, params string[] parts)
        {
            if (string.IsNullOrEmpty(root)) return;
            candidates.Add(Path.Combine(new[] { root }.Concat(parts).ToArray()));
        }

        Add(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "OpenRGB", "OpenRGB.exe");
        Add(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "OpenRGB", "OpenRGB.exe");
        Add(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OpenRGB", "OpenRGB.exe");
        Add(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "OpenRGB", "OpenRGB.exe");
        Add(Environment.GetEnvironmentVariable("ProgramData"), "chocolatey", "lib", "openrgb", "tools", "OpenRGB.exe");
        Add(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "scoop", "apps", "openrgb", "current", "OpenRGB.exe");
        // portable copy dropped next to GOING-DARK.exe
        Add(AppPaths.ExecutableDirectory, "OpenRGB", "OpenRGB.exe");
        Add(AppPaths.ExecutableDirectory, "OpenRGB.exe");

        foreach (var path in candidates)
        {
            if (File.Exists(path))
                return new OpenRgbInstallation(path, "file system", FileVersion(path));
        }
        return null;
    }

    private static string? FileVersion(string path)
    {
        try
        {
            var info = FileVersionInfo.GetVersionInfo(path);
            return string.IsNullOrWhiteSpace(info.ProductVersion) ? info.FileVersion : info.ProductVersion;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Launch an already-installed OpenRGB with its SDK server enabled. Only ever called from an
    /// explicit user action - GOING DARK does not start other people's software on its own.
    /// </summary>
    public static bool StartServer(OpenRgbInstallation installation, out string message)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = installation.ExecutablePath,
                Arguments = "--server --startminimized",
                UseShellExecute = true,
                WorkingDirectory = Path.GetDirectoryName(installation.ExecutablePath) ?? ""
            };
            var proc = Process.Start(psi);
            if (proc is null)
            {
                message = "Windows refused to start OpenRGB.";
                return false;
            }
            DiagLog.Info(Src, $"launched {installation.ExecutablePath} --server --startminimized");
            message = "OpenRGB is starting. Rescan in a moment.";
            return true;
        }
        catch (Exception ex)
        {
            DiagLog.Warn(Src, $"could not launch OpenRGB: {ex.Message}");
            message = $"Could not launch OpenRGB: {ex.Message}";
            return false;
        }
    }
}
