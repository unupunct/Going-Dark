namespace GoingDark.Core.Models;

/// <summary>Device classes GOING DARK understands. Mirrors the OpenRGB device type set.</summary>
public enum RgbDeviceKind
{
    Unknown = 0,
    Motherboard,
    Dram,
    Gpu,
    Cooler,
    LedStrip,
    Keyboard,
    Mouse,
    MouseMat,
    Headset,
    Microphone,
    Speaker,
    Light,
    Keypad,
    Storage,
    Case,
    Controller,
    Accessory,
    Virtual
}

/// <summary>Per-device control state shown in the device list.</summary>
public enum DeviceStatus
{
    /// <summary>Enumerated by a backend, no operation attempted yet.</summary>
    Detected = 0,

    /// <summary>Enumerated and a working off-path exists.</summary>
    Ready,

    /// <summary>Every controllable zone was set off and (where possible) verified.</summary>
    Dark,

    /// <summary>Some zones went off, others did not.</summary>
    Partial,

    /// <summary>An off attempt was made and failed.</summary>
    Failed,

    /// <summary>No backend can control this device. Never counted as a failure.</summary>
    Unsupported,

    /// <summary>Previous state was restored.</summary>
    Restored,

    /// <summary>Backend went away between scan and operation.</summary>
    Unknown
}

/// <summary>Availability of a whole backend.</summary>
public enum BackendAvailability
{
    /// <summary>Not present on this machine at all.</summary>
    NotInstalled = 0,

    /// <summary>Vendor software found but GOING DARK has no control interface for it.</summary>
    DetectedNoControl,

    /// <summary>Installed but its control interface is not reachable right now
    /// (for example OpenRGB is installed but the SDK server is not running).</summary>
    InstalledNotRunning,

    /// <summary>Reachable and usable for control.</summary>
    Available,

    /// <summary>Present but errored during detection.</summary>
    Error
}

public enum OperationOutcome
{
    /// <summary>Every controllable device was handled.</summary>
    Success = 0,

    /// <summary>At least one controllable device could not be handled.</summary>
    Partial,

    /// <summary>Nothing RGB-capable was found.</summary>
    NoDevices,

    /// <summary>No backend was usable.</summary>
    BackendUnavailable,

    /// <summary>The operation itself failed.</summary>
    Failed
}

/// <summary>Process exit codes, documented for RMM / Task Scheduler use.</summary>
public static class ExitCodes
{
    public const int Success = 0;
    public const int PartialSuccess = 1;
    public const int NoRgbDetected = 2;
    public const int BackendUnavailable = 3;
    public const int OperationFailed = 4;

    public static int From(OperationOutcome outcome) => outcome switch
    {
        OperationOutcome.Success => Success,
        OperationOutcome.Partial => PartialSuccess,
        OperationOutcome.NoDevices => NoRgbDetected,
        OperationOutcome.BackendUnavailable => BackendUnavailable,
        _ => OperationFailed
    };
}
