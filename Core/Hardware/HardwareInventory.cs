using System.Management;
using System.Text.RegularExpressions;
using GoingDark.Core.Diagnostics;
using GoingDark.Core.Models;

namespace GoingDark.Core.Hardware;

public enum RgbEvidence
{
    /// <summary>No reason to believe this device has lighting.</summary>
    None = 0,

    /// <summary>The device's own name or hardware id mentions RGB / LED / lighting.</summary>
    NameDeclaresLighting,

    /// <summary>Matches a known dedicated lighting controller.</summary>
    KnownLightingController,

    /// <summary>A control backend enumerated it - the only conclusive evidence.</summary>
    BackendConfirmed
}

public sealed class HardwareDevice
{
    public required string Name { get; init; }
    public string Manufacturer { get; init; } = "";
    public string Model { get; init; } = "";
    public string HardwareId { get; init; } = "";
    public string Category { get; init; } = "";
    public string PnpClass { get; init; } = "";
    public string? VendorId { get; init; }
    public string? ProductId { get; init; }
    public string? VendorName { get; init; }
    public RgbDeviceKind LikelyKind { get; init; } = RgbDeviceKind.Unknown;

    /// <summary>Why (if at all) this device is treated as a lighting candidate.</summary>
    public RgbEvidence Evidence { get; init; } = RgbEvidence.None;

    public string? EvidenceNote { get; init; }

    public bool IsRgbCandidate => Evidence is RgbEvidence.NameDeclaresLighting or RgbEvidence.KnownLightingController;
}

public sealed class HardwareSnapshot
{
    public List<HardwareDevice> All { get; } = [];
    public string? Motherboard { get; set; }
    public string? MotherboardVendor { get; set; }
    public List<string> Warnings { get; } = [];

    public IEnumerable<HardwareDevice> RgbCandidates => All.Where(d => d.IsRgbCandidate);

    public IEnumerable<HardwareDevice> ByVendorId(string vid) =>
        All.Where(d => string.Equals(d.VendorId, vid, StringComparison.OrdinalIgnoreCase));
}

/// <summary>
/// Reads what hardware is present using WMI. This builds context, not conclusions:
/// a device is only ever treated as a lighting candidate when its own name says so or it is a
/// known lighting controller. Being made by a company that also sells RGB gear proves nothing.
/// </summary>
public static class HardwareInventory
{
    private const string Src = "Hardware";

    /// <summary>USB vendor ids seen on RGB-capable gear. Used for naming and grouping only.</summary>
    public static readonly Dictionary<string, string> UsbVendors = new(StringComparer.OrdinalIgnoreCase)
    {
        ["1B1C"] = "Corsair",
        ["1532"] = "Razer",
        ["046D"] = "Logitech",
        ["1038"] = "SteelSeries",
        ["0B05"] = "ASUS",
        ["1462"] = "MSI",
        ["0414"] = "Gigabyte",
        ["3633"] = "NZXT",
        ["1E71"] = "NZXT",
        ["2516"] = "Cooler Master",
        ["1E7D"] = "ROCCAT",
        ["3402"] = "Thermaltake",
        ["264A"] = "Thermaltake",
        ["0C45"] = "Sonix",
        ["320F"] = "Evision",
        ["28DA"] = "EVGA",
        ["3151"] = "Patriot / Viper",
        ["2F0E"] = "Ducky",
        ["04D9"] = "Holtek",
        ["1A2C"] = "China Resource Semico",
        ["258A"] = "SINO WEALTH",
        ["1044"] = "Chicony / Zippy",
        ["3538"] = "Kingston / HyperX",
        ["0951"] = "Kingston / HyperX"
    };

    private static readonly string[] LightingKeywords =
    [
        "rgb", " led", "led ", "lighting", "chroma", "aura", "mystic light", "rgb fusion",
        "polychrome", "icue", "lighting node", "commander pro", "hue 2", "hue+", "sync controller",
        "argb", "addressable", "lightstrip", "light strip", "lighting controller"
    ];

    private static readonly string[] KnownLightingControllers =
    [
        "lighting node", "commander pro", "commander core", "rgb controller", "led controller",
        "hue 2", "hue+", "smart device", "rgb & fan controller", "rgb and fan controller",
        "aura led", "aura addressable", "argb controller", "rgbfusion", "sync controller"
    ];

    public static HardwareSnapshot Scan(CancellationToken ct = default)
    {
        var snapshot = new HardwareSnapshot();
        DiagLog.Info(Src, "starting hardware discovery");

        ScanBaseBoard(snapshot, ct);
        ScanMemory(snapshot, ct);
        ScanVideoControllers(snapshot, ct);
        ScanPnpDevices(snapshot, ct);

        var candidates = snapshot.RgbCandidates.Count();
        DiagLog.Info(Src, $"hardware discovery complete - {snapshot.All.Count} device(s) inventoried, " +
                          $"{candidates} with declared lighting");
        return snapshot;
    }

    private static void ScanBaseBoard(HardwareSnapshot snapshot, CancellationToken ct)
    {
        Query("SELECT Manufacturer, Product, SerialNumber FROM Win32_BaseBoard", snapshot, ct, obj =>
        {
            var vendor = Str(obj, "Manufacturer");
            var product = Str(obj, "Product");
            snapshot.MotherboardVendor = vendor;
            snapshot.Motherboard = string.IsNullOrWhiteSpace(product) ? vendor : $"{vendor} {product}".Trim();

            snapshot.All.Add(new HardwareDevice
            {
                Name = snapshot.Motherboard ?? "Motherboard",
                Manufacturer = vendor,
                Model = product,
                HardwareId = Str(obj, "SerialNumber"),
                Category = "Motherboard",
                LikelyKind = RgbDeviceKind.Motherboard,
                Evidence = RgbEvidence.None,
                EvidenceNote = "motherboard lighting can only be confirmed by a control backend"
            });
        });
    }

    private static void ScanMemory(HardwareSnapshot snapshot, CancellationToken ct)
    {
        var slot = 0;
        Query("SELECT Manufacturer, PartNumber, BankLabel, DeviceLocator, Capacity FROM Win32_PhysicalMemory",
            snapshot, ct, obj =>
            {
                slot++;
                var vendor = Str(obj, "Manufacturer");
                var part = Str(obj, "PartNumber");
                var locator = Str(obj, "DeviceLocator");
                var name = string.IsNullOrWhiteSpace(part) ? $"RAM #{slot}" : $"{part} ({locator})";

                var declares = MentionsLighting(part) || MentionsLighting(vendor);
                snapshot.All.Add(new HardwareDevice
                {
                    Name = name,
                    Manufacturer = vendor,
                    Model = part,
                    HardwareId = locator,
                    Category = "Memory",
                    LikelyKind = RgbDeviceKind.Dram,
                    Evidence = declares ? RgbEvidence.NameDeclaresLighting : RgbEvidence.None,
                    EvidenceNote = declares
                        ? "module part number declares lighting"
                        : "RGB memory is only visible through a control backend (SMBus)"
                });
            });
    }

    private static void ScanVideoControllers(HardwareSnapshot snapshot, CancellationToken ct)
    {
        Query("SELECT Name, AdapterCompatibility, PNPDeviceID, DriverVersion FROM Win32_VideoController",
            snapshot, ct, obj =>
            {
                var name = Str(obj, "Name");
                if (string.IsNullOrWhiteSpace(name)) return;
                var vendor = Str(obj, "AdapterCompatibility");
                var pnp = Str(obj, "PNPDeviceID");

                snapshot.All.Add(new HardwareDevice
                {
                    Name = name,
                    Manufacturer = vendor,
                    Model = name,
                    HardwareId = pnp,
                    Category = "Display",
                    PnpClass = "Display",
                    LikelyKind = RgbDeviceKind.Gpu,
                    Evidence = MentionsLighting(name) ? RgbEvidence.NameDeclaresLighting : RgbEvidence.None,
                    EvidenceNote = "GPU lighting can only be confirmed by a control backend"
                });
            });
    }

    private static void ScanPnpDevices(HardwareSnapshot snapshot, CancellationToken ct)
    {
        const string query =
            "SELECT Name, Manufacturer, DeviceID, PNPClass, Service, Status FROM Win32_PnPEntity " +
            "WHERE PNPClass = 'HIDClass' OR PNPClass = 'USB' OR PNPClass = 'Keyboard' OR " +
            "PNPClass = 'Mouse' OR PNPClass = 'MEDIA' OR PNPClass = 'USBDevice'";

        Query(query, snapshot, ct, obj =>
        {
            var name = Str(obj, "Name");
            if (string.IsNullOrWhiteSpace(name)) return;

            var deviceId = Str(obj, "DeviceID");
            var pnpClass = Str(obj, "PNPClass");
            var manufacturer = Str(obj, "Manufacturer");

            var (vid, pid) = ParseVidPid(deviceId);
            var vendorName = vid is not null && UsbVendors.TryGetValue(vid, out var vn) ? vn : null;

            // Skip the noise: hubs, composite parents, generic input stacks.
            if (IsUninteresting(name, deviceId)) return;

            var evidence = RgbEvidence.None;
            string? note = null;

            if (KnownLightingControllers.Any(k => name.Contains(k, StringComparison.OrdinalIgnoreCase)))
            {
                evidence = RgbEvidence.KnownLightingController;
                note = "recognised lighting controller";
            }
            else if (MentionsLighting(name))
            {
                evidence = RgbEvidence.NameDeclaresLighting;
                note = "device name declares lighting";
            }

            snapshot.All.Add(new HardwareDevice
            {
                Name = name,
                Manufacturer = string.IsNullOrWhiteSpace(manufacturer) ? vendorName ?? "" : manufacturer,
                Model = name,
                HardwareId = deviceId,
                Category = "Peripheral",
                PnpClass = pnpClass,
                VendorId = vid,
                ProductId = pid,
                VendorName = vendorName,
                LikelyKind = GuessKind(name, pnpClass),
                Evidence = evidence,
                EvidenceNote = note
            });
        });
    }

    private static bool IsUninteresting(string name, string deviceId)
    {
        ReadOnlySpan<string> noise =
        [
            "USB Root Hub", "Generic USB Hub", "USB Composite Device", "USB Input Device",
            "HID-compliant vendor-defined device", "HID-compliant consumer control device",
            "HID-compliant system controller", "USB Attached SCSI", "Microsoft Hardware",
            "HID-compliant device", "USB Mass Storage"
        ];
        foreach (var n in noise)
        {
            if (name.StartsWith(n, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return deviceId.StartsWith("ROOT\\", StringComparison.OrdinalIgnoreCase);
    }

    private static RgbDeviceKind GuessKind(string name, string pnpClass)
    {
        var n = name.ToLowerInvariant();
        if (n.Contains("keyboard") || pnpClass.Equals("Keyboard", StringComparison.OrdinalIgnoreCase))
            return RgbDeviceKind.Keyboard;
        if (n.Contains("mouse") || pnpClass.Equals("Mouse", StringComparison.OrdinalIgnoreCase))
            return RgbDeviceKind.Mouse;
        if (n.Contains("headset") || n.Contains("headphone")) return RgbDeviceKind.Headset;
        if (n.Contains("mousepad") || n.Contains("mouse mat") || n.Contains("mousemat")) return RgbDeviceKind.MouseMat;
        if (n.Contains("microphone") || n.Contains(" mic ")) return RgbDeviceKind.Microphone;
        if (n.Contains("speaker")) return RgbDeviceKind.Speaker;
        if (n.Contains("fan") || n.Contains("cooler") || n.Contains("aio")) return RgbDeviceKind.Cooler;
        if (n.Contains("controller") || n.Contains("hub")) return RgbDeviceKind.Controller;
        if (n.Contains("strip")) return RgbDeviceKind.LedStrip;
        return RgbDeviceKind.Unknown;
    }

    private static bool MentionsLighting(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        var t = text.ToLowerInvariant();
        return LightingKeywords.Any(k => t.Contains(k, StringComparison.Ordinal));
    }

    private static readonly Regex VidPidRegex =
        new(@"VID_(?<vid>[0-9A-F]{4})&PID_(?<pid>[0-9A-F]{4})",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static (string? Vid, string? Pid) ParseVidPid(string deviceId)
    {
        var m = VidPidRegex.Match(deviceId ?? "");
        return m.Success
            ? (m.Groups["vid"].Value.ToUpperInvariant(), m.Groups["pid"].Value.ToUpperInvariant())
            : (null, null);
    }

    private static string Str(ManagementBaseObject obj, string property)
    {
        try
        {
            return obj[property]?.ToString()?.Trim() ?? "";
        }
        catch
        {
            return "";
        }
    }

    private static void Query(string wql, HardwareSnapshot snapshot, CancellationToken ct,
        Action<ManagementBaseObject> handler)
    {
        try
        {
            using var searcher = new ManagementObjectSearcher("root\\CIMV2", wql);
            using var results = searcher.Get();
            foreach (var o in results)
            {
                ct.ThrowIfCancellationRequested();
                using var obj = (ManagementObject)o;
                try { handler(obj); }
                catch (Exception ex) { DiagLog.Debug(Src, $"row skipped: {ex.GetType().Name}"); }
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            var msg = $"WMI query failed ({ex.GetType().Name}): {wql.Split(" FROM ").LastOrDefault()}";
            snapshot.Warnings.Add(msg);
            DiagLog.Warn(Src, msg);
        }
    }
}
