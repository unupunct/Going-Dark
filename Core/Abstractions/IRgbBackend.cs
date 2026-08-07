using System.Text.Json.Nodes;
using GoingDark.Core.Models;

namespace GoingDark.Core.Abstractions;

/// <summary>
/// A snapshot of a backend's lighting state, captured before going dark so it can be restored.
/// Each backend owns the shape of <see cref="Data"/>.
/// </summary>
public sealed class BackendSnapshot
{
    public required string BackendId { get; init; }
    public DateTime CapturedUtc { get; init; } = DateTime.UtcNow;

    /// <summary>Backend-defined payload.</summary>
    public JsonNode? Data { get; init; }

    /// <summary>True when the backend knows the capture is incomplete (RESTORE LIMITED).</summary>
    public bool Partial { get; init; }

    public string? Note { get; init; }
}

/// <summary>
/// Every lighting control path in GOING DARK implements this. Nothing outside
/// <c>Core/Backends</c> knows what OpenRGB, Chroma or iCUE are.
/// </summary>
public interface IRgbBackend
{
    /// <summary>Stable identifier, e.g. "openrgb".</summary>
    string Id { get; }

    /// <summary>Name shown in the backend list, e.g. "OPENRGB".</summary>
    string DisplayName { get; }

    /// <summary>Lower runs first. OpenRGB is the primary backend and owns the lowest number.</summary>
    int Priority { get; }

    /// <summary>
    /// True when this backend can only report that vendor software exists.
    /// Such backends always return NOT SUPPORTED from <see cref="SetOffAsync"/>.
    /// </summary>
    bool IsDetectionOnly { get; }

    /// <summary>Probe the machine. Must never throw.</summary>
    Task<BackendStatus> DetectAsync(CancellationToken ct);

    /// <summary>Last known status without re-probing hardware.</summary>
    Task<BackendStatus> GetStatusAsync(CancellationToken ct);

    /// <summary>Enumerate controllable devices. Empty list when unavailable.</summary>
    Task<IReadOnlyList<DeviceCapability>> GetDevicesAsync(CancellationToken ct);

    /// <summary>Zones for one previously enumerated device.</summary>
    Task<IReadOnlyList<RgbZoneInfo>> GetZonesAsync(string deviceId, CancellationToken ct);

    /// <summary>
    /// Read back the current mode / colour / brightness configuration so it can be restored later.
    /// Returns null when this backend cannot read state.
    /// </summary>
    Task<BackendSnapshot?> CaptureStateAsync(CancellationToken ct);

    /// <summary>Turn every controllable device off. Must never throw.</summary>
    Task<BackendOperationResult> SetOffAsync(CancellationToken ct);

    /// <summary>
    /// Restore the supplied snapshot. When <paramref name="snapshot"/> is null the backend
    /// should hand control back to the vendor software if it can, or report RESTORE LIMITED.
    /// </summary>
    Task<BackendOperationResult> SetOnAsync(BackendSnapshot? snapshot, CancellationToken ct);
}

/// <summary>Convenience base with the boilerplate every backend repeats.</summary>
public abstract class RgbBackendBase : IRgbBackend
{
    public abstract string Id { get; }
    public abstract string DisplayName { get; }
    public virtual int Priority => 100;
    public virtual bool IsDetectionOnly => false;

    protected BackendStatus LastStatus { get; set; }

    protected RgbBackendBase()
    {
        LastStatus = new BackendStatus { BackendId = "", DisplayName = "" };
    }

    public abstract Task<BackendStatus> DetectAsync(CancellationToken ct);

    public virtual Task<BackendStatus> GetStatusAsync(CancellationToken ct)
    {
        if (string.IsNullOrEmpty(LastStatus.BackendId))
            return DetectAsync(ct);
        return Task.FromResult(LastStatus);
    }

    public virtual Task<IReadOnlyList<DeviceCapability>> GetDevicesAsync(CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<DeviceCapability>>(Array.Empty<DeviceCapability>());

    public virtual Task<IReadOnlyList<RgbZoneInfo>> GetZonesAsync(string deviceId, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<RgbZoneInfo>>(Array.Empty<RgbZoneInfo>());

    public virtual Task<BackendSnapshot?> CaptureStateAsync(CancellationToken ct) =>
        Task.FromResult<BackendSnapshot?>(null);

    public abstract Task<BackendOperationResult> SetOffAsync(CancellationToken ct);

    public abstract Task<BackendOperationResult> SetOnAsync(BackendSnapshot? snapshot, CancellationToken ct);

    protected BackendOperationResult Unsupported(string reason) => new()
    {
        BackendId = Id,
        ErrorMessage = reason,
        BackendFailed = false
    };
}
