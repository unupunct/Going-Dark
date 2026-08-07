using GoingDark.Core.Abstractions;
using GoingDark.Core.Hardware;
using GoingDark.Core.Models;

namespace GoingDark.Core.Backends.Vendor;

/// <summary>
/// A backend that can only tell you the vendor's software is there.
/// <para>
/// ASUS Aura, MSI Mystic Light, Gigabyte RGB Fusion, ASRock Polychrome, SteelSeries GG and
/// NZXT CAM have no local control interface GOING DARK can legitimately use: their SDKs are
/// either unavailable, require a vendor-signed application, or are simply undocumented.
/// Reverse-engineering them to claim compatibility is not something this application does, so
/// these backends report DETECTED and return NOT SUPPORTED from every control call. Their
/// devices are usually still reachable through OpenRGB.
/// </para>
/// </summary>
public sealed class VendorDetectionBackend : RgbBackendBase
{
    private readonly VendorSoftwareSpec _spec;
    private readonly string _reason;

    public VendorDetectionBackend(VendorSoftwareSpec spec, string displayName, int priority, string reason)
    {
        _spec = spec;
        _reason = reason;
        DisplayName = displayName;
        Priority = priority;
        LastStatus = new BackendStatus { BackendId = Id, DisplayName = displayName };
    }

    public override string Id => _spec.Id;
    public override string DisplayName { get; }
    public override int Priority { get; }
    public override bool IsDetectionOnly => true;

    public VendorSoftwareInfo? Software { get; private set; }

    public override Task<BackendStatus> DetectAsync(CancellationToken ct) => Task.Run(() =>
    {
        var info = VendorSoftwareDetector.Detect(_spec);
        Software = info;

        var status = new BackendStatus
        {
            BackendId = Id,
            DisplayName = DisplayName,
            InstallPath = info.InstallPath,
            VendorProcessRunning = info.Running,
            Availability = info.Installed
                ? BackendAvailability.DetectedNoControl
                : BackendAvailability.NotInstalled,
            Detail = info.Installed ? _reason : $"{DisplayName} not found"
        };

        LastStatus = status;
        return status;
    }, ct);

    public override Task<BackendOperationResult> SetOffAsync(CancellationToken ct) =>
        Task.FromResult(new BackendOperationResult
        {
            BackendId = Id,
            ErrorMessage = _reason
        });

    public override Task<BackendOperationResult> SetOnAsync(BackendSnapshot? snapshot, CancellationToken ct) =>
        Task.FromResult(new BackendOperationResult
        {
            BackendId = Id,
            ErrorMessage = _reason
        });
}
