using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using GoingDark.Core.Abstractions;
using GoingDark.Core.Diagnostics;
using GoingDark.Core.Hardware;
using GoingDark.Core.Models;

namespace GoingDark.Core.Backends.Logitech;

/// <summary>
/// Logitech Illumination SDK backend (LogitechLedEnginesWrapper.dll).
/// <para>
/// The wrapper library is part of the Logitech LED SDK, which GOING DARK is not allowed to
/// redistribute. G HUB alone does not place it anywhere discoverable, so on most machines this
/// backend correctly reports NOT SUPPORTED instead of pretending it can help. Drop the SDK's
/// x64 <c>LogitechLedEnginesWrapper.dll</c> next to GOING-DARK.exe to enable it.
/// </para>
/// </summary>
public sealed class LogitechBackend : RgbBackendBase, IDisposable
{
    private const string Src = "Logitech";
    private const int LogiDeviceTypeAll = 0x0007;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.I1)]
    private delegate bool InitWithNameFn([MarshalAs(UnmanagedType.LPStr)] string name);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.I1)]
    private delegate bool BoolFn();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.I1)]
    private delegate bool SetTargetDeviceFn(int targetDevice);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.I1)]
    private delegate bool SetLightingFn(int r, int g, int b);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void VoidFn();

    private IntPtr _library;
    private InitWithNameFn? _initWithName;
    private BoolFn? _init;
    private BoolFn? _saveCurrent;
    private BoolFn? _restore;
    private SetTargetDeviceFn? _setTarget;
    private SetLightingFn? _setLighting;
    private VoidFn? _shutdown;

    private bool _initialised;
    private bool _savedLighting;
    private string? _loadError;
    private string? _libraryPath;
    private VendorSoftwareInfo? _ghub;

    public LogitechBackend()
    {
        LastStatus = new BackendStatus { BackendId = Id, DisplayName = DisplayName };
    }

    public override string Id => "logitech";
    public override string DisplayName => "LOGITECH";
    public override int Priority => 30;

    /// <summary>Logitech USB devices found by the hardware scan, used only for naming.</summary>
    public IReadOnlyList<HardwareDevice> DetectedLogitechHardware { get; set; } = Array.Empty<HardwareDevice>();

    private static IEnumerable<string> CandidatePaths()
    {
        yield return Path.Combine(AppPaths.ExecutableDirectory, "LogitechLedEnginesWrapper.dll");

        var pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        var common = Environment.GetEnvironmentVariable("CommonProgramFiles");

        foreach (var root in new[] { pf, pf86, common })
        {
            if (string.IsNullOrEmpty(root)) continue;
            yield return Path.Combine(root, "LGHUB", "LogitechLedEnginesWrapper.dll");
            yield return Path.Combine(root, "Logitech Gaming Software", "SDK", "LED", "x64", "LogitechLedEnginesWrapper.dll");
            yield return Path.Combine(root, "Logishrd", "LED", "x64", "LogitechLedEnginesWrapper.dll");
            yield return Path.Combine(root, "Logitech", "LED", "x64", "LogitechLedEnginesWrapper.dll");
        }
    }

    private bool TryLoadLibrary()
    {
        if (_library != IntPtr.Zero) return true;

        foreach (var path in CandidatePaths())
        {
            if (!File.Exists(path)) continue;
            try
            {
                if (!NativeLibrary.TryLoad(path, out var handle)) continue;

                _setLighting = Get<SetLightingFn>(handle, "LogiLedSetLighting");
                _shutdown = Get<VoidFn>(handle, "LogiLedShutdown");
                if (_setLighting is null || _shutdown is null)
                {
                    NativeLibrary.Free(handle);
                    _loadError = $"{Path.GetFileName(path)} is missing required exports";
                    continue;
                }

                _initWithName = Get<InitWithNameFn>(handle, "LogiLedInitWithName");
                _init = Get<BoolFn>(handle, "LogiLedInit");
                _saveCurrent = Get<BoolFn>(handle, "LogiLedSaveCurrentLighting");
                _restore = Get<BoolFn>(handle, "LogiLedRestoreLighting");
                _setTarget = Get<SetTargetDeviceFn>(handle, "LogiLedSetTargetDevice");

                _library = handle;
                _libraryPath = path;
                _loadError = null;
                DiagLog.Info(Src, $"loaded Logitech LED SDK from {path}");
                return true;
            }
            catch (Exception ex)
            {
                _loadError = $"{Path.GetFileName(path)}: {ex.GetType().Name}: {ex.Message}";
            }
        }

        _loadError ??= "Logitech LED SDK wrapper (LogitechLedEnginesWrapper.dll) not found";
        return false;
    }

    private static T? Get<T>(IntPtr handle, string name) where T : Delegate =>
        NativeLibrary.TryGetExport(handle, name, out var addr) && addr != IntPtr.Zero
            ? Marshal.GetDelegateForFunctionPointer<T>(addr)
            : null;

    private bool EnsureInitialised(out string? error)
    {
        if (_initialised)
        {
            error = null;
            return true;
        }

        if (!TryLoadLibrary())
        {
            error = _loadError;
            return false;
        }

        try
        {
            var ok = _initWithName?.Invoke("GOING DARK") ?? _init?.Invoke() ?? false;
            if (!ok)
            {
                error = "LogiLedInit failed - G HUB / Logitech Gaming Software is not accepting SDK clients";
                return false;
            }
            _setTarget?.Invoke(LogiDeviceTypeAll);
            _initialised = true;
            error = null;
            return true;
        }
        catch (Exception ex)
        {
            error = $"LogiLedInit threw {ex.GetType().Name}: {ex.Message}";
            return false;
        }
    }

    // ------------------------------------------------------------------ detect

    public override Task<BackendStatus> DetectAsync(CancellationToken ct) => Task.Run(() =>
    {
        var status = new BackendStatus { BackendId = Id, DisplayName = DisplayName };

        _ghub = VendorSoftwareDetector.Detect(
            VendorSoftwareDetector.KnownSoftware.First(s => s.Id == "logitech"));
        status.InstallPath = _ghub.InstallPath;
        status.VendorProcessRunning = _ghub.Running;

        if (!TryLoadLibrary())
        {
            status.Availability = _ghub.Installed
                ? BackendAvailability.DetectedNoControl
                : BackendAvailability.NotInstalled;
            status.Detail = _ghub.Installed
                ? "G HUB found, but the Logitech LED SDK wrapper is not present - control not available"
                : "Logitech software and LED SDK not found";
            LastStatus = status;
            return status;
        }

        if (!EnsureInitialised(out var error))
        {
            status.Availability = BackendAvailability.InstalledNotRunning;
            status.Detail = error;
            LastStatus = status;
            return status;
        }

        status.Availability = BackendAvailability.Available;
        status.DeviceCount = 1;
        status.Detail = $"Logitech LED SDK ({Path.GetFileName(_libraryPath)}), all-device lighting";
        LastStatus = status;
        return status;
    }, ct);

    // ------------------------------------------------------------------ devices

    public override Task<IReadOnlyList<DeviceCapability>> GetDevicesAsync(CancellationToken ct) => Task.Run(() =>
    {
        if (!LastStatus.CanControl)
            return (IReadOnlyList<DeviceCapability>)Array.Empty<DeviceCapability>();

        // The Illumination SDK addresses "all Logitech devices" as one target - it has no
        // enumeration. Reporting one aggregate device is the truthful representation.
        var count = DetectedLogitechHardware.Count;
        var name = count > 0
            ? $"Logitech lighting ({count} device(s) detected)"
            : "Logitech lighting (all devices)";

        return (IReadOnlyList<DeviceCapability>)new List<DeviceCapability>
        {
            new()
            {
                Id = $"{Id}:all",
                BackendId = Id,
                BackendName = DisplayName,
                DeviceName = name,
                Manufacturer = "Logitech",
                Model = "LED SDK target: all",
                Kind = RgbDeviceKind.Accessory,
                BackendHandle = "all",
                Supported = true,
                CanTurnOff = true,
                CanRestore = _saveCurrent is not null && _restore is not null,
                SessionHeld = true,
                Status = DeviceStatus.Ready,
                Detail = "Logitech LED SDK (reverts to G HUB when GOING DARK exits)"
            }
        };
    }, ct);

    // ------------------------------------------------------------------ off / restore

    public override Task<BackendSnapshot?> CaptureStateAsync(CancellationToken ct) => Task.Run<BackendSnapshot?>(() =>
    {
        if (!EnsureInitialised(out _)) return null;

        var saved = false;
        try { saved = _saveCurrent?.Invoke() ?? false; }
        catch (Exception ex) { DiagLog.Debug(Src, $"LogiLedSaveCurrentLighting threw {ex.GetType().Name}"); }

        _savedLighting = saved;
        return new BackendSnapshot
        {
            BackendId = Id,
            Data = new JsonObject { ["savedInSdk"] = saved },
            Partial = !saved,
            Note = saved
                ? "current lighting saved inside the Logitech SDK"
                : "the Logitech SDK would not save the current lighting"
        };
    }, ct);

    public override Task<BackendOperationResult> SetOffAsync(CancellationToken ct) => Task.Run(() =>
    {
        var result = new BackendOperationResult { BackendId = Id };
        const string deviceId = "logitech:all";

        if (!EnsureInitialised(out var error))
        {
            result.BackendFailed = true;
            result.ErrorMessage = error;
            return result;
        }

        result.DevicesAttempted++;
        try
        {
            _setTarget?.Invoke(LogiDeviceTypeAll);
            var ok = _setLighting!(0, 0, 0);
            if (ok)
            {
                result.DevicesSucceeded++;
                result.Devices[deviceId] = new DeviceOperationResult
                {
                    DeviceId = deviceId,
                    Status = DeviceStatus.Dark,
                    SessionHeld = true,
                    Detail = "all Logitech lighting set to 0%"
                };
                result.Notice = "Logitech devices stay dark only while GOING DARK is running";
                DiagLog.Info(Src, "  Logitech lighting -> DARK (session-held)");
            }
            else
            {
                result.DevicesFailed++;
                result.Devices[deviceId] = new DeviceOperationResult
                {
                    DeviceId = deviceId,
                    Status = DeviceStatus.Failed,
                    ErrorMessage = "LogiLedSetLighting returned false"
                };
                DiagLog.Warn(Src, "  Logitech lighting -> FAILED (LogiLedSetLighting returned false)");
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
        }

        return result;
    }, ct);

    public override Task<BackendOperationResult> SetOnAsync(BackendSnapshot? snapshot, CancellationToken ct) => Task.Run(() =>
    {
        var result = new BackendOperationResult { BackendId = Id };
        const string deviceId = "logitech:all";

        if (!_initialised)
        {
            result.RestoreLimited = true;
            result.ErrorMessage = "Logitech SDK session is not open";
            return result;
        }

        result.DevicesAttempted++;
        try
        {
            var ok = _savedLighting && (_restore?.Invoke() ?? false);
            result.DevicesSucceeded++;
            result.Devices[deviceId] = new DeviceOperationResult
            {
                DeviceId = deviceId,
                Status = DeviceStatus.Restored,
                Detail = ok ? "previous lighting restored via the SDK" : "control returned to G HUB"
            };
            if (!ok)
            {
                result.RestoreLimited = true;
                result.Notice = "the Logitech SDK had no saved lighting to restore; G HUB resumes control";
            }
        }
        catch (Exception ex)
        {
            result.DevicesFailed++;
            result.RestoreLimited = true;
            result.Devices[deviceId] = new DeviceOperationResult
            {
                DeviceId = deviceId,
                Status = DeviceStatus.Failed,
                ErrorMessage = ex.Message
            };
        }

        return result;
    }, ct);

    public void Dispose()
    {
        try
        {
            if (_initialised) _shutdown?.Invoke();
        }
        catch { /* ignored */ }
        _initialised = false;
    }
}
