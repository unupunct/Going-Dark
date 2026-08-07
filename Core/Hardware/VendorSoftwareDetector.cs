using System.Diagnostics;
using Microsoft.Win32;
using GoingDark.Core.Diagnostics;

namespace GoingDark.Core.Hardware;

public sealed record VendorSoftwareSpec(
    string Id,
    string DisplayName,
    string[] ProcessNames,
    string[] ServiceNames,
    string[] RelativeInstallPaths,
    string[] UninstallNameFragments);

public sealed class VendorSoftwareInfo
{
    public required string Id { get; init; }
    public required string DisplayName { get; init; }
    public bool Installed { get; set; }
    public bool Running { get; set; }
    public bool ServiceInstalled { get; set; }
    public string? InstallPath { get; set; }
    public string? Version { get; set; }
    public List<string> RunningProcesses { get; } = [];

    public string StateLabel => Running ? "RUNNING" : Installed ? "INSTALLED" : "NOT FOUND";
}

/// <summary>
/// Detection only. GOING DARK never uninstalls, disables, kills or reconfigures other
/// people's RGB software - it just reports what is there so conflicts can be explained.
/// </summary>
public static class VendorSoftwareDetector
{
    private const string Src = "Vendors";

    public static readonly VendorSoftwareSpec[] KnownSoftware =
    [
        new("asus", "ASUS ARMOURY CRATE / AURA",
            ["ArmouryCrate.Service", "ArmouryCrate.UserSessionHelper", "ArmouryCrate.Bridge",
             "LightingService", "AsusCertService", "AuraService", "AURA", "ROGLiveService"],
            ["LightingService", "ArmouryCrateService", "ArmouryCrateControlInterface",
             "AsusAppService", "AsusCertService", "ASUSSoftwareManager"],
            [@"ASUS\ARMOURY CRATE Lite Service", @"LightingService", @"ASUS\AURA", @"ASUS\ARMOURY CRATE Service"],
            ["Armoury Crate", "AURA", "ASUS Framework"]),

        new("msi", "MSI CENTER / MYSTIC LIGHT",
            ["MSI Center", "MSI.CentralServer", "MysticLight_Service", "MSI.TerminalServer",
             "Mystic_Light_Service", "MSIDragonCenter", "LightKeeper"],
            ["MSI_Center_Service", "Mystic_Light_Service", "MSI Foundation Service", "MSI.CentralServer"],
            [@"MSI\MSI Center", @"MSI\One Dragon Center", @"MSI\Mystic Light", @"MSI\Dragon Center"],
            ["MSI Center", "Mystic Light", "Dragon Center"]),

        new("gigabyte", "GIGABYTE CONTROL CENTER / RGB FUSION",
            ["GCC", "GCC.Service", "RGBFusion", "RGBFusion2", "GigabyteUpdateService", "AppCenter"],
            ["GCCService", "GCCUpdateService", "RGBFusionService", "GigabyteUpdateService"],
            [@"GIGABYTE\Control Center", @"GIGABYTE\RGBFusion", @"GIGABYTE\AppCenter"],
            ["GIGABYTE Control Center", "RGB Fusion", "GIGABYTE App Center"]),

        new("asrock", "ASROCK POLYCHROME",
            ["AsrPolychromeRGB", "ASRRGBLED", "AsrPolychromeRGBSync", "ASRockPolychromeRGB"],
            ["AsrRgbLedService", "AsrAppCharger", "ASRockLedService"],
            [@"ASRock Utility\ASRRGBLED", @"ASRock Utility\Polychrome RGB", @"ASRock\Polychrome RGB"],
            ["Polychrome", "ASRock RGB"]),

        new("corsair", "CORSAIR iCUE",
            ["iCUE", "Corsair.Service", "Corsair.Service.CpuIdRemote64", "iCUEDevicePluginHost"],
            ["CorsairService", "Corsair Service", "CorsairGamingAudioConfig"],
            [@"Corsair\CORSAIR iCUE 5 Software", @"Corsair\CORSAIR iCUE 4 Software", @"Corsair\CORSAIR iCUE Software"],
            ["iCUE"]),

        new("razer", "RAZER SYNAPSE",
            ["Razer Synapse Service", "Razer Synapse 3", "RzSDKService", "Razer Central",
             "RazerAppEngine", "RzSDKServer"],
            ["Razer Synapse Service", "Razer Chroma SDK Service", "RzActionSvc"],
            [@"Razer\Synapse3", @"Razer\Razer Services", @"Razer Chroma SDK"],
            ["Razer Synapse", "Razer Chroma SDK"]),

        new("logitech", "LOGITECH G HUB",
            ["lghub", "lghub_agent", "lghub_updater", "LCore"],
            ["LGHUBUpdaterService", "LghubUpdaterService"],
            [@"LGHUB", @"Logitech Gaming Software"],
            ["Logitech G HUB", "Logitech Gaming Software"]),

        new("steelseries", "STEELSERIES GG",
            ["SteelSeriesGG", "SteelSeriesGGClient", "SteelSeriesEngine3", "SteelSeriesSonar"],
            ["SteelSeries GG Engine", "SSEngineService"],
            [@"SteelSeries\GG", @"SteelSeries\SteelSeries Engine 3"],
            ["SteelSeries GG", "SteelSeries Engine"]),

        new("nzxt", "NZXT CAM",
            ["NZXT CAM", "NZXT.CAM", "CAM"],
            ["NZXTCAM", "NZXT Web Service"],
            [@"NZXT CAM", @"NZXT\CAM"],
            ["NZXT CAM"])
    ];

    public static IReadOnlyList<VendorSoftwareInfo> DetectAll()
    {
        var results = new List<VendorSoftwareInfo>(KnownSoftware.Length);
        Process[] running;
        try { running = Process.GetProcesses(); }
        catch { running = []; }

        try
        {
            foreach (var spec in KnownSoftware)
            {
                results.Add(Detect(spec, running));
            }
        }
        finally
        {
            foreach (var p in running)
            {
                try { p.Dispose(); } catch { /* ignored */ }
            }
        }

        foreach (var r in results.Where(r => r.Installed || r.Running))
            DiagLog.Info(Src, $"{r.DisplayName}: {r.StateLabel}{(r.InstallPath is null ? "" : $" ({r.InstallPath})")}");

        return results;
    }

    public static VendorSoftwareInfo Detect(VendorSoftwareSpec spec, Process[]? runningProcesses = null)
    {
        var info = new VendorSoftwareInfo { Id = spec.Id, DisplayName = spec.DisplayName };

        try
        {
            var processes = runningProcesses ?? Process.GetProcesses();
            foreach (var p in processes)
            {
                string name;
                try { name = p.ProcessName; } catch { continue; }
                if (spec.ProcessNames.Any(n => string.Equals(n, name, StringComparison.OrdinalIgnoreCase)))
                {
                    info.Running = true;
                    if (!info.RunningProcesses.Contains(name, StringComparer.OrdinalIgnoreCase))
                        info.RunningProcesses.Add(name);
                }
            }
        }
        catch (Exception ex)
        {
            DiagLog.Debug(Src, $"{spec.DisplayName}: process scan failed ({ex.GetType().Name})");
        }

        info.ServiceInstalled = spec.ServiceNames.Any(ServiceExists);

        var (path, version) = FindInstallPath(spec);
        if (path is not null)
        {
            info.InstallPath = path;
            info.Version = version;
        }

        info.Installed = info.Running || info.ServiceInstalled || path is not null;
        return info;
    }

    private static bool ServiceExists(string serviceName)
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(
                $@"SYSTEM\CurrentControlSet\Services\{serviceName}");
            return key is not null;
        }
        catch
        {
            return false;
        }
    }

    private static (string? Path, string? Version) FindInstallPath(VendorSoftwareSpec spec)
    {
        string?[] roots =
        [
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)
        ];

        foreach (var root in roots)
        {
            if (string.IsNullOrEmpty(root)) continue;
            foreach (var rel in spec.RelativeInstallPaths)
            {
                try
                {
                    var full = Path.Combine(root, rel);
                    if (Directory.Exists(full)) return (full, null);
                }
                catch { /* invalid path characters - ignore */ }
            }
        }

        // Fall back to the uninstall registry, which also gives us a version.
        try
        {
            (RegistryHive hive, RegistryView view)[] hives =
            [
                (RegistryHive.LocalMachine, RegistryView.Registry64),
                (RegistryHive.LocalMachine, RegistryView.Registry32),
                (RegistryHive.CurrentUser, RegistryView.Registry64)
            ];

            foreach (var (hive, view) in hives)
            {
                using var baseKey = RegistryKey.OpenBaseKey(hive, view);
                using var uninstall = baseKey.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall");
                if (uninstall is null) continue;

                foreach (var subName in uninstall.GetSubKeyNames())
                {
                    using var sub = uninstall.OpenSubKey(subName);
                    if (sub?.GetValue("DisplayName") is not string display) continue;
                    if (!spec.UninstallNameFragments.Any(f =>
                            display.IndexOf(f, StringComparison.OrdinalIgnoreCase) >= 0))
                        continue;

                    var version = sub.GetValue("DisplayVersion") as string;
                    var loc = sub.GetValue("InstallLocation") as string;
                    return (string.IsNullOrWhiteSpace(loc) ? display : loc, version);
                }
            }
        }
        catch (Exception ex)
        {
            DiagLog.Debug(Src, $"{spec.DisplayName}: uninstall registry scan failed ({ex.GetType().Name})");
        }

        return (null, null);
    }
}
