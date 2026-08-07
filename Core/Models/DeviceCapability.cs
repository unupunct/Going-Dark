namespace GoingDark.Core.Models;

/// <summary>
/// One RGB zone as reported by a backend.
/// </summary>
public sealed class RgbZoneInfo
{
    public required string Name { get; init; }
    public int Index { get; init; }
    public int LedCount { get; init; }
    public bool CanTurnOff { get; init; }
}

/// <summary>
/// What GOING DARK knows and can do about a single device. Produced by
/// <see cref="Engine.RgbCapabilityEngine"/> from backend enumeration plus hardware inventory.
/// </summary>
public sealed class DeviceCapability
{
    /// <summary>Stable key: "backendId:index" for backend devices, "hw:hardwareId" for inventory.</summary>
    public required string Id { get; init; }

    public required string DeviceName { get; set; }
    public string Manufacturer { get; set; } = "";
    public string Model { get; set; } = "";
    public string HardwareId { get; set; } = "";
    public string Location { get; set; } = "";

    public required string BackendId { get; init; }
    public required string BackendName { get; init; }

    public RgbDeviceKind Kind { get; set; } = RgbDeviceKind.Unknown;

    /// <summary>True when a backend actually owns this device and exposes lighting control.</summary>
    public bool Supported { get; set; }

    public bool CanTurnOff { get; set; }
    public bool CanRestore { get; set; }

    public DeviceStatus Status { get; set; } = DeviceStatus.Detected;
    public string? ErrorMessage { get; set; }

    /// <summary>
    /// True when the vendor SDK only keeps this device dark for as long as GOING DARK holds an
    /// open session - closing the app hands lighting back to the vendor software. Surfaced in the
    /// UI and the CLI so "DARK" is never overstated.
    /// </summary>
    public bool SessionHeld { get; set; }

    /// <summary>Free-form note shown under the device row, e.g. "off via Direct mode".</summary>
    public string? Detail { get; set; }

    public int ZoneCount { get; set; }
    public int LedCount { get; set; }
    public IReadOnlyList<RgbZoneInfo> Zones { get; set; } = Array.Empty<RgbZoneInfo>();

    /// <summary>Backend-local handle (OpenRGB controller index, Corsair device id, ...).</summary>
    public string BackendHandle { get; set; } = "";

    public string KindLabel => Kind switch
    {
        RgbDeviceKind.Motherboard => "Motherboard",
        RgbDeviceKind.Dram => "RAM",
        RgbDeviceKind.Gpu => "GPU",
        RgbDeviceKind.Cooler => "Cooler",
        RgbDeviceKind.LedStrip => "LED Strip",
        RgbDeviceKind.Keyboard => "Keyboard",
        RgbDeviceKind.Mouse => "Mouse",
        RgbDeviceKind.MouseMat => "Mousepad",
        RgbDeviceKind.Headset => "Headset",
        RgbDeviceKind.Microphone => "Microphone",
        RgbDeviceKind.Speaker => "Speaker",
        RgbDeviceKind.Light => "Light",
        RgbDeviceKind.Keypad => "Keypad",
        RgbDeviceKind.Storage => "Storage",
        RgbDeviceKind.Case => "Case",
        RgbDeviceKind.Controller => "Controller",
        RgbDeviceKind.Accessory => "Accessory",
        RgbDeviceKind.Virtual => "Virtual",
        _ => "Device"
    };
}
