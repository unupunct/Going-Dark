namespace GoingDark.Core.Models;

/// <summary>
/// Result of a backend's <c>DetectAsync</c> / <c>GetStatusAsync</c>.
/// </summary>
public sealed class BackendStatus
{
    public required string BackendId { get; init; }
    public required string DisplayName { get; init; }

    public BackendAvailability Availability { get; set; } = BackendAvailability.NotInstalled;

    /// <summary>Short label rendered next to the backend name in the UI.</summary>
    public string StateLabel => Availability switch
    {
        BackendAvailability.Available => "AVAILABLE",
        BackendAvailability.InstalledNotRunning => "NOT RUNNING",
        BackendAvailability.DetectedNoControl => "DETECTED",
        BackendAvailability.Error => "ERROR",
        _ => "NOT INSTALLED"
    };

    /// <summary>True when this backend can actually change lighting right now.</summary>
    public bool CanControl => Availability == BackendAvailability.Available;

    public int DeviceCount { get; set; }

    /// <summary>Human readable explanation - install path, port, why it cannot control, etc.</summary>
    public string? Detail { get; set; }

    /// <summary>Set when detection hit an error.</summary>
    public string? ErrorMessage { get; set; }

    public bool RequiresElevation { get; set; }

    /// <summary>Vendor software that was found installed, even if we cannot drive it.</summary>
    public string? InstallPath { get; set; }

    /// <summary>True if a vendor process is currently running (used for conflict detection).</summary>
    public bool VendorProcessRunning { get; set; }

    public static BackendStatus NotInstalled(string id, string name, string? detail = null) => new()
    {
        BackendId = id,
        DisplayName = name,
        Availability = BackendAvailability.NotInstalled,
        Detail = detail
    };
}

/// <summary>Outcome of a backend-level off / restore operation.</summary>
public sealed class BackendOperationResult
{
    public required string BackendId { get; init; }

    public int DevicesAttempted { get; set; }
    public int DevicesSucceeded { get; set; }
    public int DevicesFailed { get; set; }
    public int DevicesUnsupported { get; set; }

    /// <summary>Per-device outcome keyed by <see cref="DeviceCapability.Id"/>.</summary>
    public Dictionary<string, DeviceOperationResult> Devices { get; } = new();

    public bool BackendFailed { get; set; }
    public string? ErrorMessage { get; set; }

    /// <summary>True when the backend could only partially restore prior state.</summary>
    public bool RestoreLimited { get; set; }

    public string? Notice { get; set; }
}

public sealed class DeviceOperationResult
{
    public required string DeviceId { get; init; }
    public DeviceStatus Status { get; set; }
    public string? Detail { get; set; }
    public string? ErrorMessage { get; set; }

    /// <summary>True when the backend read the device state back and confirmed it.</summary>
    public bool Verified { get; set; }

    /// <summary>True when the device only stays dark while GOING DARK holds a vendor SDK session.</summary>
    public bool SessionHeld { get; set; }
}
