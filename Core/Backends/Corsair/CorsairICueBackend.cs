using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using GoingDark.Core.Abstractions;
using GoingDark.Core.Diagnostics;
using GoingDark.Core.Hardware;
using GoingDark.Core.Models;
using static GoingDark.Core.Backends.Corsair.CorsairNative;

namespace GoingDark.Core.Backends.Corsair;

/// <summary>
/// Controls Corsair hardware through the public iCUE SDK v4, loaded from an existing iCUE
/// installation. Like every vendor SDK session, iCUE resumes its own lighting when the client
/// disconnects, so these devices are reported as session-held.
/// </summary>
public sealed class CorsairICueBackend : RgbBackendBase, IDisposable
{
    private const string Src = "iCUE";

    private readonly object _sync = new();
    private readonly ManualResetEventSlim _connected = new(false);

    // The callback is handed to native code; it must stay rooted for the whole session.
    private SessionStateChangedHandler? _stateHandler;
    private GCHandle _handlerHandle;

    private bool _sessionOpen;
    private List<DeviceRecord> _devices = [];
    private readonly Dictionary<string, List<ulong>> _ledIds = new();
    private readonly HashSet<string> _controlled = [];
    private VendorSoftwareInfo? _icue;

    public CorsairICueBackend()
    {
        LastStatus = new BackendStatus { BackendId = Id, DisplayName = DisplayName };
    }

    public override string Id => "corsair";
    public override string DisplayName => "CORSAIR iCUE";
    public override int Priority => 20;

    // ------------------------------------------------------------------ detect

    public override Task<BackendStatus> DetectAsync(CancellationToken ct) => Task.Run(() =>
    {
        var status = new BackendStatus { BackendId = Id, DisplayName = DisplayName };

        _icue = VendorSoftwareDetector.Detect(
            VendorSoftwareDetector.KnownSoftware.First(s => s.Id == "corsair"));
        status.InstallPath = _icue.InstallPath;
        status.VendorProcessRunning = _icue.Running;

        if (!TryLoad())
        {
            status.Availability = _icue.Installed
                ? BackendAvailability.DetectedNoControl
                : BackendAvailability.NotInstalled;
            status.Detail = _icue.Installed
                ? $"iCUE installed but its SDK library is unavailable ({LoadError})"
                : "Corsair iCUE not found";
            LastStatus = status;
            return status;
        }

        try
        {
            if (!EnsureConnected(out var error))
            {
                status.Availability = BackendAvailability.InstalledNotRunning;
                status.Detail = error;
                LastStatus = status;
                return status;
            }

            var err = GetDevices(CorsairDeviceType.All, out var devices);
            if (err != CorsairError.Success)
            {
                status.Availability = BackendAvailability.Error;
                status.ErrorMessage = err.ToString();
                status.Detail = $"iCUE SDK device enumeration returned {err}";
                LastStatus = status;
                return status;
            }

            lock (_sync) _devices = devices;

            status.Availability = BackendAvailability.Available;
            status.DeviceCount = devices.Count;
            status.Detail = $"iCUE SDK v4 ({Path.GetFileName(LibraryPath)}), {devices.Count} device(s)";
            DiagLog.Info(Src, $"connected - {devices.Count} device(s)");
            foreach (var d in devices)
                DiagLog.Debug(Src, $"  {d.Type} \"{d.Model}\" - {d.LedCount} LED(s)");
        }
        catch (Exception ex)
        {
            status.Availability = BackendAvailability.Error;
            status.ErrorMessage = ex.Message;
            status.Detail = $"iCUE SDK error: {ex.GetType().Name}: {ex.Message}";
            DiagLog.Warn(Src, status.Detail);
        }

        LastStatus = status;
        return status;
    }, ct);

    private bool EnsureConnected(out string? error)
    {
        lock (_sync)
        {
            if (_sessionOpen)
            {
                error = null;
                return true;
            }
        }

        try
        {
            _connected.Reset();
            _stateHandler = OnSessionStateChanged;
            _handlerHandle = GCHandle.Alloc(_stateHandler);
            var fnPtr = Marshal.GetFunctionPointerForDelegate(_stateHandler);

            var err = CorsairNative.Connect(fnPtr);
            if (err != CorsairError.Success)
            {
                error = $"CorsairConnect returned {err}";
                DiagLog.Info(Src, error);
                ReleaseHandler();
                return false;
            }

            if (!_connected.Wait(TimeSpan.FromSeconds(5)))
            {
                error = "iCUE did not accept the SDK session within 5 s (is iCUE running with SDK enabled?)";
                DiagLog.Info(Src, error);
                try { CorsairNative.Disconnect(); } catch { /* ignored */ }
                ReleaseHandler();
                return false;
            }

            lock (_sync) _sessionOpen = true;
            error = null;
            return true;
        }
        catch (Exception ex)
        {
            error = $"iCUE SDK connect failed: {ex.GetType().Name}: {ex.Message}";
            DiagLog.Warn(Src, error);
            ReleaseHandler();
            return false;
        }
    }

    private void OnSessionStateChanged(IntPtr context, IntPtr eventData)
    {
        try
        {
            if (eventData == IntPtr.Zero) return;
            var evt = Marshal.PtrToStructure<CorsairSessionStateChanged>(eventData);
            var state = (CorsairSessionState)evt.State;
            DiagLog.Debug(Src, $"session state -> {state}");

            if (state == CorsairSessionState.Connected)
            {
                _connected.Set();
            }
            else if (state is CorsairSessionState.Closed or CorsairSessionState.ConnectionLost
                     or CorsairSessionState.ConnectionRefused or CorsairSessionState.Timeout)
            {
                lock (_sync) _sessionOpen = false;
                _connected.Reset();
            }
        }
        catch
        {
            // A callback from native code must never throw back across the boundary.
        }
    }

    private void ReleaseHandler()
    {
        try { if (_handlerHandle.IsAllocated) _handlerHandle.Free(); } catch { /* ignored */ }
        _stateHandler = null;
    }

    // ------------------------------------------------------------------ devices

    public override Task<IReadOnlyList<DeviceCapability>> GetDevicesAsync(CancellationToken ct) => Task.Run(() =>
    {
        List<DeviceRecord> devices;
        lock (_sync) devices = _devices;

        var list = new List<DeviceCapability>(devices.Count);
        foreach (var d in devices)
        {
            var controllable = d.LedCount > 0;
            list.Add(new DeviceCapability
            {
                Id = $"{Id}:{d.Id}",
                BackendId = Id,
                BackendName = DisplayName,
                DeviceName = string.IsNullOrWhiteSpace(d.Model) ? d.Type.ToString() : d.Model,
                Manufacturer = "Corsair",
                Model = d.Model,
                HardwareId = d.Serial,
                Kind = MapKind(d.Type),
                BackendHandle = d.Id,
                LedCount = d.LedCount,
                ZoneCount = d.ChannelCount,
                Supported = controllable,
                CanTurnOff = controllable,
                CanRestore = controllable,
                SessionHeld = true,
                Status = controllable ? DeviceStatus.Ready : DeviceStatus.Unsupported,
                ErrorMessage = controllable ? null : "iCUE reports no controllable LEDs",
                Detail = controllable ? "iCUE SDK session control (reverts to iCUE on exit)" : null
            });
        }
        return (IReadOnlyList<DeviceCapability>)list;
    }, ct);

    internal static RgbDeviceKind MapKind(CorsairDeviceType t) => t switch
    {
        CorsairDeviceType.Keyboard => RgbDeviceKind.Keyboard,
        CorsairDeviceType.Mouse => RgbDeviceKind.Mouse,
        CorsairDeviceType.Mousemat => RgbDeviceKind.MouseMat,
        CorsairDeviceType.Headset or CorsairDeviceType.HeadsetStand => RgbDeviceKind.Headset,
        CorsairDeviceType.FanLedController or CorsairDeviceType.LedController => RgbDeviceKind.Controller,
        CorsairDeviceType.MemoryModule => RgbDeviceKind.Dram,
        CorsairDeviceType.Cooler => RgbDeviceKind.Cooler,
        CorsairDeviceType.Motherboard => RgbDeviceKind.Motherboard,
        CorsairDeviceType.GraphicsCard => RgbDeviceKind.Gpu,
        _ => RgbDeviceKind.Unknown
    };

    // ------------------------------------------------------------------ off / restore

    public override Task<BackendSnapshot?> CaptureStateAsync(CancellationToken ct) => Task.FromResult<BackendSnapshot?>(
        new BackendSnapshot
        {
            BackendId = Id,
            Data = new JsonObject { ["mechanism"] = "session" },
            Partial = true,
            Note = "the iCUE SDK cannot read current lighting; restore releases control back to iCUE"
        });

    public override Task<BackendOperationResult> SetOffAsync(CancellationToken ct) => Task.Run(() =>
    {
        var result = new BackendOperationResult { BackendId = Id };

        if (!IsLoaded)
        {
            result.ErrorMessage = LoadError ?? "iCUE SDK library not loaded";
            return result;
        }

        if (!EnsureConnected(out var error))
        {
            result.BackendFailed = true;
            result.ErrorMessage = error;
            return result;
        }

        var err = GetDevices(CorsairDeviceType.All, out var devices);
        if (err != CorsairError.Success)
        {
            result.BackendFailed = true;
            result.ErrorMessage = $"device enumeration returned {err}";
            return result;
        }
        lock (_sync) _devices = devices;

        DiagLog.Info(Src, $"turning off {devices.Count} device(s)");

        foreach (var d in devices)
        {
            ct.ThrowIfCancellationRequested();
            var deviceId = $"{Id}:{d.Id}";
            var label = string.IsNullOrWhiteSpace(d.Model) ? d.Type.ToString() : d.Model;

            if (d.LedCount <= 0)
            {
                result.DevicesUnsupported++;
                result.Devices[deviceId] = new DeviceOperationResult
                {
                    DeviceId = deviceId,
                    Status = DeviceStatus.Unsupported,
                    ErrorMessage = "iCUE reports no controllable LEDs"
                };
                DiagLog.Info(Src, $"  {label} -> UNSUPPORTED (no controllable LEDs)");
                continue;
            }

            result.DevicesAttempted++;
            try
            {
                var posErr = GetLedIds(d.Id, d.LedCount, out var ledIds);
                if (posErr != CorsairError.Success || ledIds.Count == 0)
                {
                    result.DevicesFailed++;
                    result.Devices[deviceId] = new DeviceOperationResult
                    {
                        DeviceId = deviceId,
                        Status = DeviceStatus.Failed,
                        ErrorMessage = $"CorsairGetLedPositions returned {posErr}"
                    };
                    DiagLog.Warn(Src, $"  {label} -> FAILED (LED positions: {posErr})");
                    continue;
                }

                lock (_sync) _ledIds[d.Id] = ledIds;

                // Exclusive control makes the change stick against iCUE's own effects. It is not
                // required for the write to be accepted, so a refusal is not fatal.
                var ctrl = RequestControl(d.Id, CorsairAccessLevel.ExclusiveLightingControl);
                if (ctrl == CorsairError.Success) lock (_sync) _controlled.Add(d.Id);

                var setErr = SetLedColors(d.Id, ledIds, 0, 0, 0);
                if (setErr == CorsairError.Success)
                {
                    result.DevicesSucceeded++;
                    result.Devices[deviceId] = new DeviceOperationResult
                    {
                        DeviceId = deviceId,
                        Status = DeviceStatus.Dark,
                        SessionHeld = true,
                        Verified = false,
                        Detail = ctrl == CorsairError.Success
                            ? $"{ledIds.Count} LED(s) set to black, exclusive control held"
                            : $"{ledIds.Count} LED(s) set to black, shared layer ({ctrl})"
                    };
                    DiagLog.Info(Src, $"  {label} -> DARK ({ledIds.Count} LEDs, session-held)");
                }
                else
                {
                    result.DevicesFailed++;
                    result.Devices[deviceId] = new DeviceOperationResult
                    {
                        DeviceId = deviceId,
                        Status = DeviceStatus.Failed,
                        ErrorMessage = $"CorsairSetLedColors returned {setErr}"
                    };
                    DiagLog.Warn(Src, $"  {label} -> FAILED (SetLedColors: {setErr})");
                }
            }
            catch (Exception ex)
            {
                result.DevicesFailed++;
                result.Devices[deviceId] = new DeviceOperationResult
                {
                    DeviceId = deviceId,
                    Status = DeviceStatus.Failed,
                    ErrorMessage = $"{ex.GetType().Name}: {ex.Message}"
                };
                DiagLog.Warn(Src, $"  {label} -> FAILED ({ex.GetType().Name}: {ex.Message})");
            }
        }

        if (result.DevicesSucceeded > 0)
            result.Notice = "Corsair devices stay dark only while GOING DARK is running";

        return result;
    }, ct);

    public override Task<BackendOperationResult> SetOnAsync(BackendSnapshot? snapshot, CancellationToken ct) => Task.Run(() =>
    {
        var result = new BackendOperationResult { BackendId = Id };

        if (!IsLoaded)
        {
            result.ErrorMessage = "iCUE SDK library not loaded";
            return result;
        }

        List<string> controlled;
        lock (_sync) controlled = _controlled.ToList();

        foreach (var id in controlled)
        {
            var deviceId = $"{Id}:{id}";
            result.DevicesAttempted++;
            try
            {
                var err = ReleaseControl(id);
                result.DevicesSucceeded++;
                result.Devices[deviceId] = new DeviceOperationResult
                {
                    DeviceId = deviceId,
                    Status = DeviceStatus.Restored,
                    Detail = err == CorsairError.Success
                        ? "control released back to iCUE"
                        : $"control release returned {err}"
                };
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
            }
        }

        lock (_sync) _controlled.Clear();

        result.RestoreLimited = true;
        result.Notice = "iCUE restores its own profile; the exact previous state is not readable via the SDK";
        DiagLog.Info(Src, "released lighting control back to iCUE");
        return result;
    }, ct);

    public void Dispose()
    {
        try
        {
            List<string> controlled;
            lock (_sync) controlled = _controlled.ToList();
            foreach (var id in controlled)
            {
                try { ReleaseControl(id); } catch { /* ignored */ }
            }

            bool open;
            lock (_sync) open = _sessionOpen;
            if (open) CorsairNative.Disconnect();
        }
        catch { /* ignored */ }
        finally
        {
            ReleaseHandler();
            _connected.Dispose();
        }
    }
}
