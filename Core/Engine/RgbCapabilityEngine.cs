using GoingDark.Core.Abstractions;
using GoingDark.Core.Diagnostics;
using GoingDark.Core.Hardware;
using GoingDark.Core.Models;

namespace GoingDark.Core.Engine;

public sealed class ConflictInfo
{
    public required string Title { get; init; }
    public required string Message { get; init; }
    public List<string> Parties { get; } = [];
}

public sealed class CapabilityMap
{
    public List<DeviceCapability> Devices { get; } = [];
    public List<BackendStatus> Backends { get; } = [];
    public HardwareSnapshot Hardware { get; set; } = new();
    public List<VendorSoftwareInfo> VendorSoftware { get; } = [];
    public ConflictInfo? Conflict { get; set; }

    /// <summary>Devices a backend can actually turn off.</summary>
    public IEnumerable<DeviceCapability> Controllable => Devices.Where(d => d.CanTurnOff);

    /// <summary>Lighting candidates nothing can control - reported, never counted as failures.</summary>
    public IEnumerable<DeviceCapability> Uncontrollable => Devices.Where(d => !d.CanTurnOff);

    public int ControllableCount => Controllable.Count();
    public int UncontrollableCount => Uncontrollable.Count();
    public bool AnyBackendAvailable => Backends.Any(b => b.CanControl);
}

/// <summary>
/// Turns raw backend enumeration plus the hardware inventory into one capability map:
/// which devices exist, which backend owns each, and what can honestly be done to it.
/// </summary>
public sealed class RgbCapabilityEngine
{
    private const string Src = "Capability";

    public async Task<CapabilityMap> BuildAsync(
        IReadOnlyList<IRgbBackend> backends,
        Func<string, bool> isBackendEnabled,
        HardwareSnapshot hardware,
        IReadOnlyList<VendorSoftwareInfo> vendorSoftware,
        CancellationToken ct)
    {
        var map = new CapabilityMap { Hardware = hardware };
        map.VendorSoftware.AddRange(vendorSoftware);

        foreach (var backend in backends)
        {
            ct.ThrowIfCancellationRequested();

            BackendStatus status;
            try
            {
                status = await backend.GetStatusAsync(ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                status = new BackendStatus
                {
                    BackendId = backend.Id,
                    DisplayName = backend.DisplayName,
                    Availability = BackendAvailability.Error,
                    ErrorMessage = ex.Message,
                    Detail = $"detection threw {ex.GetType().Name}"
                };
                DiagLog.Warn(Src, $"{backend.DisplayName}: detection threw {ex.GetType().Name}: {ex.Message}");
            }

            if (!isBackendEnabled(backend.Id) && status.Availability == BackendAvailability.Available)
            {
                status.Availability = BackendAvailability.DetectedNoControl;
                status.Detail = "disabled in settings";
            }

            map.Backends.Add(status);

            if (!status.CanControl || backend.IsDetectionOnly) continue;

            try
            {
                var devices = await backend.GetDevicesAsync(ct).ConfigureAwait(false);
                map.Devices.AddRange(devices);
            }
            catch (Exception ex)
            {
                DiagLog.Warn(Src, $"{backend.DisplayName}: device enumeration threw {ex.GetType().Name}: {ex.Message}");
            }
        }

        AddUncontrolledHardwareCandidates(map);
        map.Conflict = AnalyseConflicts(map);

        DiagLog.Info(Src, $"capability map: {map.ControllableCount} controllable device(s), " +
                          $"{map.UncontrollableCount} without a control backend, " +
                          $"{map.Backends.Count(b => b.CanControl)} usable backend(s)");
        return map;
    }

    /// <summary>
    /// Devices whose own name says they have lighting but which no backend claimed. These are
    /// listed as UNSUPPORTED so the user knows GOING DARK did not silently skip them.
    /// </summary>
    private static void AddUncontrolledHardwareCandidates(CapabilityMap map)
    {
        foreach (var hw in map.Hardware.RgbCandidates)
        {
            var alreadyOwned = map.Devices.Any(d =>
                (!string.IsNullOrEmpty(d.HardwareId) &&
                 hw.HardwareId.Contains(d.HardwareId, StringComparison.OrdinalIgnoreCase)) ||
                NamesMatch(d.DeviceName, hw.Name));

            if (alreadyOwned) continue;

            map.Devices.Add(new DeviceCapability
            {
                Id = $"hw:{hw.HardwareId}",
                BackendId = "none",
                BackendName = "NONE",
                DeviceName = hw.Name,
                Manufacturer = hw.Manufacturer,
                Model = hw.Model,
                HardwareId = hw.HardwareId,
                Kind = hw.LikelyKind,
                Supported = false,
                CanTurnOff = false,
                CanRestore = false,
                Status = DeviceStatus.Unsupported,
                ErrorMessage = "no control backend claims this device",
                Detail = hw.EvidenceNote
            });
        }
    }

    private static bool NamesMatch(string a, string b)
    {
        static string Norm(string s) => new(s.Where(char.IsLetterOrDigit).ToArray());
        var na = Norm(a);
        var nb = Norm(b);
        if (na.Length < 5 || nb.Length < 5) return false;
        return na.Contains(nb, StringComparison.OrdinalIgnoreCase)
               || nb.Contains(na, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Two pieces of software driving the same LEDs fight each other. GOING DARK reports that
    /// and lets the user decide - it never closes anybody's software.
    /// </summary>
    private static ConflictInfo? AnalyseConflicts(CapabilityMap map)
    {
        var runningVendors = map.VendorSoftware
            .Where(v => v.Running && v.Id != "openrgb")
            .Select(v => v.DisplayName)
            .ToList();

        if (runningVendors.Count == 0) return null;

        var openRgb = map.Backends.FirstOrDefault(b => b.BackendId == "openrgb");
        var openRgbUsable = openRgb?.CanControl == true;

        if (!openRgbUsable && runningVendors.Count < 2) return null;

        var info = new ConflictInfo
        {
            Title = "RGB CONTROL CONFLICT",
            Message = openRgbUsable
                ? "Some devices may be controlled by another RGB application. OpenRGB and vendor software can overwrite each other's settings."
                : "More than one vendor RGB application is running. They can overwrite each other's settings."
        };

        if (openRgbUsable) info.Parties.Add("OPENRGB AVAILABLE");
        foreach (var v in runningVendors) info.Parties.Add($"{v.ToUpperInvariant()} RUNNING");

        DiagLog.Warn(Src, $"possible control conflict: {string.Join(", ", info.Parties)}");
        return info;
    }
}
