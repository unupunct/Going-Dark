using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using GoingDark.Core.Abstractions;
using GoingDark.Core.Diagnostics;
using GoingDark.Core.Hardware;
using GoingDark.Core.Models;

namespace GoingDark.Core.Backends.Razer;

/// <summary>
/// Drives Razer lighting through the documented Chroma SDK REST interface on localhost:54235.
/// <para>
/// Chroma is a session protocol: an application registers, applies effects while it holds the
/// session alive with heartbeats, and Synapse takes lighting back the moment the session ends.
/// GOING DARK therefore reports Razer devices as <see cref="DeviceCapability.SessionHeld"/> -
/// genuinely dark, but only while the app is running. That limitation is stated everywhere the
/// result is shown rather than papered over.
/// </para>
/// </summary>
public sealed class RazerChromaBackend : RgbBackendBase, IDisposable
{
    private const string Src = "Chroma";
    private const string InitUrl = "http://localhost:54235/razer/chromasdk";
    private const int SdkPort = 54235;

    /// <summary>Chroma endpoints. There is no device enumeration in the REST API - these are categories.</summary>
    private static readonly (string Endpoint, RgbDeviceKind Kind, string Label)[] Categories =
    [
        ("keyboard",   RgbDeviceKind.Keyboard, "Razer keyboard"),
        ("mouse",      RgbDeviceKind.Mouse,    "Razer mouse"),
        ("headset",    RgbDeviceKind.Headset,  "Razer headset"),
        ("mousepad",   RgbDeviceKind.MouseMat, "Razer mousepad"),
        ("keypad",     RgbDeviceKind.Keypad,   "Razer keypad"),
        ("chromalink", RgbDeviceKind.Light,    "Razer Chroma Link")
    ];

    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(4) };
    private readonly object _sync = new();

    private string? _sessionUri;
    private Timer? _heartbeat;
    private VendorSoftwareInfo? _synapse;

    /// <summary>
    /// Razer USB devices found by the hardware scan. Used only to name and scope the device list;
    /// when empty the backend reports a single aggregate entry rather than inventing devices.
    /// </summary>
    public IReadOnlyList<HardwareDevice> DetectedRazerHardware { get; set; } = Array.Empty<HardwareDevice>();

    public RazerChromaBackend()
    {
        LastStatus = new BackendStatus { BackendId = Id, DisplayName = DisplayName };
    }

    public override string Id => "razer";
    public override string DisplayName => "RAZER CHROMA";
    public override int Priority => 10;

    // ------------------------------------------------------------------ detect

    public override Task<BackendStatus> DetectAsync(CancellationToken ct) => Task.Run(() =>
    {
        var status = new BackendStatus { BackendId = Id, DisplayName = DisplayName };

        _synapse = VendorSoftwareDetector.Detect(
            VendorSoftwareDetector.KnownSoftware.First(s => s.Id == "razer"));
        status.InstallPath = _synapse.InstallPath;
        status.VendorProcessRunning = _synapse.Running;

        var listening = IsPortListening(SdkPort);

        if (listening)
        {
            status.Availability = BackendAvailability.Available;
            status.Detail = "Chroma SDK REST server on localhost:54235";
            status.DeviceCount = CountCategories();
            DiagLog.Info(Src, $"Chroma SDK server reachable - {status.DeviceCount} controllable categor(ies)");
        }
        else if (_synapse.Installed)
        {
            status.Availability = BackendAvailability.InstalledNotRunning;
            status.Detail = _synapse.Running
                ? "Synapse is running but the Chroma SDK server is not listening on 54235"
                : "Razer Synapse installed, Chroma SDK server not running";
            DiagLog.Info(Src, status.Detail);
        }
        else
        {
            status.Availability = BackendAvailability.NotInstalled;
            status.Detail = "Razer Synapse / Chroma SDK not found";
        }

        LastStatus = status;
        return status;
    }, ct);

    private int CountCategories() => ResolveCategories().Count;

    /// <summary>
    /// Which Chroma categories to act on. If the hardware scan found Razer USB devices we scope
    /// to what those devices actually are; otherwise we fall back to one aggregate entry rather
    /// than claiming six devices that may not exist.
    /// </summary>
    private List<(string Endpoint, RgbDeviceKind Kind, string Label)> ResolveCategories()
    {
        var razer = DetectedRazerHardware;
        if (razer.Count == 0) return [];

        var wanted = new List<(string, RgbDeviceKind, string)>();
        foreach (var (endpoint, kind, label) in Categories)
        {
            var match = razer.FirstOrDefault(h => h.LikelyKind == kind);
            if (match is not null) wanted.Add((endpoint, kind, match.Name));
        }

        if (wanted.Count == 0)
        {
            // Razer hardware is present but we could not classify it - use the catch-all endpoint.
            wanted.Add(("chromalink", RgbDeviceKind.Light, $"Razer Chroma ({razer.Count} device(s))"));
        }
        return wanted;
    }

    private static bool IsPortListening(int port)
    {
        try
        {
            using var tcp = new TcpClient();
            using var cts = new CancellationTokenSource(600);
            tcp.ConnectAsync(IPAddress.Loopback, port, cts.Token).AsTask().GetAwaiter().GetResult();
            return true;
        }
        catch
        {
            return false;
        }
    }

    // ------------------------------------------------------------------ devices

    public override Task<IReadOnlyList<DeviceCapability>> GetDevicesAsync(CancellationToken ct) => Task.Run(() =>
    {
        if (!LastStatus.CanControl)
            return (IReadOnlyList<DeviceCapability>)Array.Empty<DeviceCapability>();

        var list = new List<DeviceCapability>();
        foreach (var (endpoint, kind, label) in ResolveCategories())
        {
            list.Add(new DeviceCapability
            {
                Id = $"{Id}:{endpoint}",
                BackendId = Id,
                BackendName = DisplayName,
                DeviceName = label,
                Manufacturer = "Razer",
                Model = endpoint,
                Kind = kind,
                BackendHandle = endpoint,
                Supported = true,
                CanTurnOff = true,
                CanRestore = true,
                SessionHeld = true,
                Status = DeviceStatus.Ready,
                Detail = "Chroma session control (reverts to Synapse when GOING DARK exits)"
            });
        }
        return (IReadOnlyList<DeviceCapability>)list;
    }, ct);

    // ------------------------------------------------------------------ session

    private bool EnsureSession(out string? error)
    {
        lock (_sync)
        {
            if (_sessionUri is not null)
            {
                error = null;
                return true;
            }
        }

        try
        {
            var body = new
            {
                title = "GOING DARK",
                description = "RGB shutdown utility",
                author = new { name = "unupunct", contact = "https://github.com/unupunct" },
                device_supported = Categories.Select(c => c.Endpoint).ToArray(),
                category = "application"
            };

            using var response = _http.PostAsJsonAsync(InitUrl, body).GetAwaiter().GetResult();
            if (!response.IsSuccessStatusCode)
            {
                error = $"Chroma SDK returned HTTP {(int)response.StatusCode} on session init";
                return false;
            }

            var json = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
            var node = JsonNode.Parse(json);
            var uri = node?["uri"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(uri))
            {
                error = "Chroma SDK session init returned no URI";
                return false;
            }

            lock (_sync)
            {
                _sessionUri = uri.TrimEnd('/');
                _heartbeat = new Timer(_ => Heartbeat(), null, 2000, 5000);
            }

            DiagLog.Info(Src, "Chroma session opened");
            error = null;
            return true;
        }
        catch (Exception ex)
        {
            error = $"Chroma SDK session init failed: {ex.Message}";
            DiagLog.Warn(Src, error);
            return false;
        }
    }

    private void Heartbeat()
    {
        string? uri;
        lock (_sync) uri = _sessionUri;
        if (uri is null) return;

        try
        {
            using var response = _http.PutAsync($"{uri}/heartbeat", null).GetAwaiter().GetResult();
            if (response.IsSuccessStatusCode) return;
            DiagLog.Debug(Src, $"heartbeat rejected (HTTP {(int)response.StatusCode}) - session dropped");
        }
        catch (Exception ex)
        {
            DiagLog.Debug(Src, $"heartbeat failed ({ex.GetType().Name}) - session dropped");
        }
        CloseSession();
    }

    public void CloseSession()
    {
        string? uri;
        Timer? timer;
        lock (_sync)
        {
            uri = _sessionUri;
            timer = _heartbeat;
            _sessionUri = null;
            _heartbeat = null;
        }

        timer?.Dispose();
        if (uri is null) return;

        try
        {
            using var response = _http.DeleteAsync(uri).GetAwaiter().GetResult();
            DiagLog.Info(Src, "Chroma session closed, lighting returned to Synapse");
        }
        catch (Exception ex)
        {
            DiagLog.Debug(Src, $"session close failed ({ex.GetType().Name})");
        }
    }

    public bool HasOpenSession
    {
        get { lock (_sync) return _sessionUri is not null; }
    }

    // ------------------------------------------------------------------ off / restore

    public override Task<BackendSnapshot?> CaptureStateAsync(CancellationToken ct) => Task.FromResult<BackendSnapshot?>(
        new BackendSnapshot
        {
            BackendId = Id,
            Data = new JsonObject { ["mechanism"] = "session" },
            Partial = true,
            Note = "the Chroma REST API cannot read current lighting; restore hands control back to Synapse"
        });

    public override Task<BackendOperationResult> SetOffAsync(CancellationToken ct) => Task.Run(() =>
    {
        var result = new BackendOperationResult { BackendId = Id };

        var categories = ResolveCategories();
        if (categories.Count == 0)
        {
            result.ErrorMessage = "no Razer hardware detected to apply Chroma effects to";
            return result;
        }

        if (!EnsureSession(out var error))
        {
            result.BackendFailed = true;
            result.ErrorMessage = error;
            return result;
        }

        string uri;
        lock (_sync) uri = _sessionUri!;

        foreach (var (endpoint, _, label) in categories)
        {
            ct.ThrowIfCancellationRequested();
            var deviceId = $"{Id}:{endpoint}";
            result.DevicesAttempted++;

            try
            {
                using var response = _http
                    .PutAsJsonAsync($"{uri}/{endpoint}", new { effect = "CHROMA_NONE" }, ct)
                    .GetAwaiter().GetResult();

                if (response.IsSuccessStatusCode)
                {
                    result.DevicesSucceeded++;
                    result.Devices[deviceId] = new DeviceOperationResult
                    {
                        DeviceId = deviceId,
                        Status = DeviceStatus.Dark,
                        SessionHeld = true,
                        Verified = false,
                        Detail = "CHROMA_NONE applied, held by session"
                    };
                    DiagLog.Info(Src, $"  {label} -> DARK (session-held)");
                }
                else
                {
                    result.DevicesFailed++;
                    result.Devices[deviceId] = new DeviceOperationResult
                    {
                        DeviceId = deviceId,
                        Status = DeviceStatus.Failed,
                        ErrorMessage = $"HTTP {(int)response.StatusCode}"
                    };
                    DiagLog.Warn(Src, $"  {label} -> FAILED (HTTP {(int)response.StatusCode})");
                }
            }
            catch (Exception ex)
            {
                result.DevicesFailed++;
                result.Devices[deviceId] = new DeviceOperationResult
                {
                    DeviceId = deviceId,
                    Status = DeviceStatus.Failed,
                    ErrorMessage = ex.Message
                };
                DiagLog.Warn(Src, $"  {label} -> FAILED ({ex.GetType().Name}: {ex.Message})");
            }
        }

        if (result.DevicesSucceeded > 0)
            result.Notice = "Razer devices stay dark only while GOING DARK is running";

        return result;
    }, ct);

    public override Task<BackendOperationResult> SetOnAsync(BackendSnapshot? snapshot, CancellationToken ct) => Task.Run(() =>
    {
        var result = new BackendOperationResult { BackendId = Id };

        var categories = ResolveCategories();
        if (categories.Count == 0) return result;

        if (!HasOpenSession)
        {
            result.RestoreLimited = true;
            result.Notice = "no Chroma session was open - Synapse already owns Razer lighting";
            return result;
        }

        CloseSession();

        foreach (var (endpoint, _, label) in categories)
        {
            var deviceId = $"{Id}:{endpoint}";
            result.DevicesAttempted++;
            result.DevicesSucceeded++;
            result.Devices[deviceId] = new DeviceOperationResult
            {
                DeviceId = deviceId,
                Status = DeviceStatus.Restored,
                Detail = "control returned to Razer Synapse"
            };
        }

        // Chroma cannot report the previous configuration, so this is a hand-back, not an
        // exact restoration. Say so.
        result.RestoreLimited = true;
        result.Notice = "Synapse restores its own profile; the exact previous state is not readable via Chroma";
        return result;
    }, ct);

    public void Dispose()
    {
        CloseSession();
        _http.Dispose();
    }
}
