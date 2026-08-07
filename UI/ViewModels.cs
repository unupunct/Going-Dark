using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Media;
using GoingDark.Core.Models;

namespace GoingDark.UI;

public abstract class Observable : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    protected void Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }

    protected void Raise([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>Palette used for every status indicator in the console.</summary>
public static class StatusPalette
{
    public static readonly Brush Green = Freeze(Color.FromRgb(0x00, 0xFF, 0x9C));
    public static readonly Brush Cyan = Freeze(Color.FromRgb(0x00, 0xE0, 0xFF));
    public static readonly Brush Orange = Freeze(Color.FromRgb(0xFF, 0xA2, 0x3D));
    public static readonly Brush Red = Freeze(Color.FromRgb(0xFF, 0x2D, 0x4A));
    public static readonly Brush Gray = Freeze(Color.FromRgb(0x44, 0x56, 0x5E));
    public static readonly Brush Purple = Freeze(Color.FromRgb(0xB1, 0x4D, 0xFF));

    private static Brush Freeze(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    public static Brush For(DeviceStatus status) => status switch
    {
        DeviceStatus.Dark => Green,          // successfully controlled
        DeviceStatus.Restored => Cyan,
        DeviceStatus.Ready => Cyan,          // detected
        DeviceStatus.Detected => Cyan,
        DeviceStatus.Partial => Orange,      // partial
        DeviceStatus.Failed => Red,          // failed
        DeviceStatus.Unsupported => Gray,    // unsupported
        _ => Gray
    };

    public static string Label(DeviceStatus status) => status switch
    {
        DeviceStatus.Dark => "DARK",
        DeviceStatus.Restored => "RESTORED",
        DeviceStatus.Ready => "READY",
        DeviceStatus.Detected => "DETECTED",
        DeviceStatus.Partial => "PARTIAL",
        DeviceStatus.Failed => "FAILED",
        DeviceStatus.Unsupported => "UNSUPPORTED",
        _ => "UNKNOWN"
    };

    public static Brush For(BackendAvailability availability) => availability switch
    {
        BackendAvailability.Available => Green,
        BackendAvailability.InstalledNotRunning => Orange,
        BackendAvailability.DetectedNoControl => Cyan,
        BackendAvailability.Error => Red,
        _ => Gray
    };
}

public sealed class DeviceRowVm : Observable
{
    private DeviceStatus _status;

    public required string Id { get; init; }
    public required string Kind { get; init; }
    public required string Name { get; init; }
    public required string BackendName { get; init; }

    public DeviceStatus Status
    {
        get => _status;
        set
        {
            Set(ref _status, value);
            Raise(nameof(StatusText));
            Raise(nameof(StatusBrush));
        }
    }

    private string? _detail;
    public string? Detail
    {
        get => _detail;
        set { Set(ref _detail, value); Raise(nameof(Tooltip)); }
    }

    private bool _sessionHeld;
    public bool SessionHeld
    {
        get => _sessionHeld;
        set { Set(ref _sessionHeld, value); Raise(nameof(StatusText)); Raise(nameof(Tooltip)); }
    }

    public string StatusText => Status == DeviceStatus.Dark && SessionHeld
        ? "DARK*"
        : StatusPalette.Label(Status);

    public Brush StatusBrush => StatusPalette.For(Status);

    public string Tooltip
    {
        get
        {
            var lines = new List<string> { Name, $"Backend: {BackendName}" };
            if (!string.IsNullOrWhiteSpace(Detail)) lines.Add(Detail!);
            if (SessionHeld) lines.Add("* stays dark only while GOING DARK is running");
            return string.Join(Environment.NewLine, lines);
        }
    }

    public static DeviceRowVm From(DeviceCapability c) => new()
    {
        Id = c.Id,
        Kind = c.KindLabel,
        Name = string.IsNullOrWhiteSpace(c.DeviceName) ? c.KindLabel : c.DeviceName,
        BackendName = c.BackendName,
        Status = c.Status,
        Detail = c.Detail ?? c.ErrorMessage,
        SessionHeld = c.SessionHeld
    };
}

public sealed class BackendRowVm : Observable
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required string StateText { get; init; }
    public required Brush StateBrush { get; init; }
    public string? Detail { get; init; }
    public string CountText { get; init; } = "";
    public bool IsOpenRgb => Id == "openrgb";

    public string Tooltip => string.IsNullOrWhiteSpace(Detail) ? Name : $"{Name}\n{Detail}";

    public static BackendRowVm From(BackendStatus s) => new()
    {
        Id = s.BackendId,
        Name = s.DisplayName,
        StateText = s.StateLabel,
        StateBrush = StatusPalette.For(s.Availability),
        Detail = s.Detail ?? s.ErrorMessage,
        CountText = s.DeviceCount > 0 ? $"{s.DeviceCount} DEV" : ""
    };
}
