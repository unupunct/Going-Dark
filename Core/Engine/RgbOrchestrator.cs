using System.Diagnostics;
using GoingDark.Core.Abstractions;
using GoingDark.Core.Backends;
using GoingDark.Core.Backends.Logitech;
using GoingDark.Core.Backends.Razer;
using GoingDark.Core.Diagnostics;
using GoingDark.Core.Hardware;
using GoingDark.Core.Models;
using GoingDark.Core.Settings;
using GoingDark.Core.State;

namespace GoingDark.Core.Engine;

public enum DarkPhase
{
    Idle,
    Discovering,
    ControllersFound,
    ShuttingDown,
    Verifying,
    Complete,
    Failed
}

public sealed record PhaseUpdate(DarkPhase Phase, string Message, int Current = 0, int Total = 0);

/// <summary>Everything the UI and the CLI need to describe what just happened.</summary>
public sealed class OperationReport
{
    public required OperationOutcome Outcome { get; init; }
    public required string Title { get; init; }
    public required string Detail { get; init; }

    public int TotalControllable { get; init; }
    public int Dark { get; init; }
    public int Failed { get; init; }
    public int Unsupported { get; init; }
    public int SessionHeld { get; init; }
    public int Restored { get; init; }

    public List<string> Notices { get; } = [];
    public IReadOnlyList<DeviceCapability> Devices { get; init; } = Array.Empty<DeviceCapability>();
    public IReadOnlyList<BackendStatus> Backends { get; init; } = Array.Empty<BackendStatus>();

    public TimeSpan Duration { get; init; }
    public int ExitCode => ExitCodes.From(Outcome);
}

/// <summary>
/// The one place that knows the whole GO DARK sequence: discover hardware, detect backends,
/// enumerate devices, save state, turn lighting off, verify, and report honestly.
/// Used unchanged by the GUI and by the command line.
/// </summary>
public sealed class RgbOrchestrator : IDisposable
{
    private const string Src = "Engine";

    private readonly IReadOnlyList<IRgbBackend> _backends;
    private readonly RgbCapabilityEngine _capabilityEngine = new();
    private readonly SemaphoreSlim _gate = new(1, 1);

    private AppSettings _settings;
    private SavedState _savedState;

    public RgbOrchestrator(AppSettings settings)
    {
        _settings = settings;
        _backends = BackendRegistry.CreateAll(settings);
        _savedState = StateStore.Load();
    }

    public IReadOnlyList<IRgbBackend> Backends => _backends;
    public CapabilityMap? Map { get; private set; }
    public bool SystemIsDark { get; private set; }
    public DateTime? LastDarkUtc { get; private set; }

    public void UpdateSettings(AppSettings settings) => _settings = settings;

    // ------------------------------------------------------------------ scan

    public async Task<CapabilityMap> ScanAsync(IProgress<PhaseUpdate>? progress, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await ScanCoreAsync(progress, ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<CapabilityMap> ScanCoreAsync(IProgress<PhaseUpdate>? progress, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        progress?.Report(new PhaseUpdate(DarkPhase.Discovering, "SCANNING SYSTEM HARDWARE..."));

        var hardware = await Task.Run(() => HardwareInventory.Scan(ct), ct).ConfigureAwait(false);

        progress?.Report(new PhaseUpdate(DarkPhase.Discovering, "DETECTING RGB SOFTWARE..."));
        var vendorSoftware = await Task.Run(() => VendorSoftwareDetector.DetectAll(), ct).ConfigureAwait(false);

        // Hand the peripheral inventory to the backends that use it purely for naming.
        foreach (var b in _backends)
        {
            switch (b)
            {
                case RazerChromaBackend razer:
                    razer.DetectedRazerHardware = hardware.ByVendorId("1532").ToList();
                    break;
                case LogitechBackend logi:
                    logi.DetectedLogitechHardware = hardware.ByVendorId("046D").ToList();
                    break;
            }
        }

        progress?.Report(new PhaseUpdate(DarkPhase.Discovering, "SCANNING RGB CONTROLLERS..."));

        var detections = _backends.Select(async b =>
        {
            try
            {
                return await b.DetectAsync(ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                DiagLog.Warn(Src, $"{b.DisplayName}: detection failed ({ex.GetType().Name}: {ex.Message})");
                return new BackendStatus
                {
                    BackendId = b.Id,
                    DisplayName = b.DisplayName,
                    Availability = BackendAvailability.Error,
                    ErrorMessage = ex.Message
                };
            }
        });
        await Task.WhenAll(detections).ConfigureAwait(false);

        var map = await _capabilityEngine
            .BuildAsync(_backends, _settings.IsBackendEnabled, hardware, vendorSoftware, ct)
            .ConfigureAwait(false);

        Map = map;

        // Trust what the devices report right now, not a flag left over from a previous run.
        var controllable = map.Controllable.ToList();
        SystemIsDark = controllable.Count > 0 && controllable.All(d => d.Status == DeviceStatus.Dark);

        progress?.Report(new PhaseUpdate(DarkPhase.ControllersFound,
            map.ControllableCount > 0
                ? $"{map.ControllableCount} RGB DEVICE(S) DETECTED"
                : "NO CONTROLLABLE RGB DEVICES FOUND",
            map.ControllableCount, map.ControllableCount));

        DiagLog.Info(Src, $"scan completed in {sw.ElapsedMilliseconds} ms");
        return map;
    }

    // ------------------------------------------------------------------ go dark

    public async Task<OperationReport> GoDarkAsync(bool emergency, IProgress<PhaseUpdate>? progress, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var sw = Stopwatch.StartNew();
            DiagLog.Info(Src, emergency ? "EMERGENCY DARK requested" : "GO DARK requested");

            var map = await ScanCoreAsync(progress, ct).ConfigureAwait(false);

            var usable = _backends
                .Where(b => !b.IsDetectionOnly)
                .Where(b => _settings.IsBackendEnabled(b.Id))
                .Where(b => map.Backends.Any(s => s.BackendId == b.Id && s.CanControl))
                .ToList();

            if (usable.Count == 0)
            {
                var report = BuildReport(map, OperationOutcome.BackendUnavailable,
                    "BACKEND UNAVAILABLE", DescribeNoBackend(map), sw.Elapsed);
                SystemIsDark = false;
                return report;
            }

            // Save what is there before changing it, so RESTORE RGB has something real to use.
            progress?.Report(new PhaseUpdate(DarkPhase.ShuttingDown, "SAVING CURRENT RGB STATE..."));
            var snapshots = await CaptureAsync(usable, emergency, ct).ConfigureAwait(false);
            if (snapshots.Count > 0)
            {
                _savedState = StateStore.FromSnapshots(snapshots, systemDark: true,
                    emergency ? "emergency-dark" : "dark");
                StateStore.Save(_savedState);
            }

            progress?.Report(new PhaseUpdate(DarkPhase.ShuttingDown, "SHUTTING DOWN LIGHTING...", 0, usable.Count));

            var results = new List<BackendOperationResult>();
            if (emergency)
            {
                // Every backend fired at once, each independent - one failing does not stop the others.
                var tasks = usable.Select(b => RunOffAsync(b, ct)).ToList();
                results.AddRange(await Task.WhenAll(tasks).ConfigureAwait(false));
            }
            else
            {
                var i = 0;
                foreach (var b in usable)
                {
                    ct.ThrowIfCancellationRequested();
                    progress?.Report(new PhaseUpdate(DarkPhase.ShuttingDown,
                        $"SHUTTING DOWN {b.DisplayName}...", ++i, usable.Count));
                    results.Add(await RunOffAsync(b, ct).ConfigureAwait(false));
                }
            }

            progress?.Report(new PhaseUpdate(DarkPhase.Verifying, "VERIFYING DEVICE STATE..."));
            ApplyResults(map, results);

            var outcome = EvaluateDark(map, results, out var title, out var detail);
            var final = BuildReport(map, outcome, title, detail, sw.Elapsed);

            foreach (var notice in results.Where(r => r.Notice is not null).Select(r => r.Notice!).Distinct())
                final.Notices.Add(notice);

            SystemIsDark = outcome is OperationOutcome.Success or OperationOutcome.Partial && final.Dark > 0;
            if (SystemIsDark) LastDarkUtc = DateTime.UtcNow;

            _savedState.SystemDark = SystemIsDark;
            StateStore.Save(_savedState);

            progress?.Report(new PhaseUpdate(
                outcome == OperationOutcome.Success ? DarkPhase.Complete : DarkPhase.Failed, title));

            DiagLog.Info(Src, $"operation completed in {sw.ElapsedMilliseconds} ms - {title}: {detail}");
            return final;
        }
        finally
        {
            _gate.Release();
        }
    }

    private static async Task<BackendOperationResult> RunOffAsync(IRgbBackend backend, CancellationToken ct)
    {
        try
        {
            return await backend.SetOffAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            DiagLog.Error(Src, $"{backend.DisplayName}: SetOff threw", ex);
            return new BackendOperationResult
            {
                BackendId = backend.Id,
                BackendFailed = true,
                ErrorMessage = $"{ex.GetType().Name}: {ex.Message}"
            };
        }
    }

    private async Task<List<BackendSnapshot>> CaptureAsync(List<IRgbBackend> backends, bool emergency, CancellationToken ct)
    {
        var snapshots = new List<BackendSnapshot>();

        async Task<BackendSnapshot?> One(IRgbBackend b)
        {
            try
            {
                return await b.CaptureStateAsync(ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                DiagLog.Warn(Src, $"{b.DisplayName}: state capture threw {ex.GetType().Name}");
                return null;
            }
        }

        if (emergency)
        {
            var all = await Task.WhenAll(backends.Select(One)).ConfigureAwait(false);
            snapshots.AddRange(all.Where(s => s is not null)!);
        }
        else
        {
            foreach (var b in backends)
            {
                var s = await One(b).ConfigureAwait(false);
                if (s is not null) snapshots.Add(s);
            }
        }

        return snapshots;
    }

    // ------------------------------------------------------------------ restore

    public async Task<OperationReport> RestoreAsync(IProgress<PhaseUpdate>? progress, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var sw = Stopwatch.StartNew();
            DiagLog.Info(Src, "RESTORE RGB requested");

            var map = Map ?? await ScanCoreAsync(progress, ct).ConfigureAwait(false);
            _savedState = StateStore.Load();

            var usable = _backends
                .Where(b => !b.IsDetectionOnly)
                .Where(b => _settings.IsBackendEnabled(b.Id))
                .Where(b => map.Backends.Any(s => s.BackendId == b.Id && s.CanControl))
                .ToList();

            if (usable.Count == 0)
            {
                return BuildReport(map, OperationOutcome.BackendUnavailable,
                    "BACKEND UNAVAILABLE", DescribeNoBackend(map), sw.Elapsed);
            }

            progress?.Report(new PhaseUpdate(DarkPhase.ShuttingDown, "RESTORING RGB STATE...", 0, usable.Count));

            var results = new List<BackendOperationResult>();
            var i = 0;
            foreach (var b in usable)
            {
                ct.ThrowIfCancellationRequested();
                progress?.Report(new PhaseUpdate(DarkPhase.ShuttingDown, $"RESTORING {b.DisplayName}...", ++i, usable.Count));
                var snapshot = StateStore.ToSnapshot(_savedState, b.Id);
                try
                {
                    results.Add(await b.SetOnAsync(snapshot, ct).ConfigureAwait(false));
                }
                catch (Exception ex)
                {
                    DiagLog.Error(Src, $"{b.DisplayName}: SetOn threw", ex);
                    results.Add(new BackendOperationResult
                    {
                        BackendId = b.Id,
                        BackendFailed = true,
                        ErrorMessage = $"{ex.GetType().Name}: {ex.Message}"
                    });
                }
            }

            ApplyResults(map, results);

            var restored = results.Sum(r => r.DevicesSucceeded);
            var failed = results.Sum(r => r.DevicesFailed);
            var limited = results.Any(r => r.RestoreLimited);

            OperationOutcome outcome;
            string title, detail;
            if (restored == 0)
            {
                outcome = OperationOutcome.Failed;
                title = "RESTORE FAILED";
                detail = results.FirstOrDefault(r => r.ErrorMessage is not null)?.ErrorMessage
                         ?? "no device could be restored";
            }
            else if (failed > 0 || limited)
            {
                outcome = OperationOutcome.Partial;
                title = "RESTORE LIMITED";
                detail = failed > 0
                    ? $"{restored} device(s) restored, {failed} could not be"
                    : "the previous state could not be reproduced exactly";
            }
            else
            {
                outcome = OperationOutcome.Success;
                title = "RGB RESTORED";
                detail = $"{restored} device(s) returned to their previous state";
            }

            var report = BuildReport(map, outcome, title, detail, sw.Elapsed, restored);
            foreach (var notice in results.Where(r => r.Notice is not null).Select(r => r.Notice!).Distinct())
                report.Notices.Add(notice);

            SystemIsDark = false;
            _savedState.SystemDark = false;
            StateStore.Save(_savedState);

            progress?.Report(new PhaseUpdate(DarkPhase.Complete, title));
            DiagLog.Info(Src, $"restore completed in {sw.ElapsedMilliseconds} ms - {title}");
            return report;
        }
        finally
        {
            _gate.Release();
        }
    }

    // ------------------------------------------------------------------ reporting

    private static void ApplyResults(CapabilityMap map, List<BackendOperationResult> results)
    {
        foreach (var result in results)
        {
            foreach (var device in map.Devices.Where(d => d.BackendId == result.BackendId))
            {
                if (result.Devices.TryGetValue(device.Id, out var deviceResult))
                {
                    device.Status = deviceResult.Status;
                    device.ErrorMessage = deviceResult.ErrorMessage;
                    device.SessionHeld = deviceResult.SessionHeld || device.SessionHeld;
                    if (deviceResult.Detail is not null) device.Detail = deviceResult.Detail;
                }
                else if (result.BackendFailed)
                {
                    device.Status = DeviceStatus.Failed;
                    device.ErrorMessage = result.ErrorMessage;
                }
            }
        }
    }

    private static OperationOutcome EvaluateDark(CapabilityMap map, List<BackendOperationResult> results,
        out string title, out string detail)
    {
        var controllable = map.Controllable.ToList();
        var dark = controllable.Count(d => d.Status == DeviceStatus.Dark);
        var failed = controllable.Count(d => d.Status is DeviceStatus.Failed or DeviceStatus.Partial);
        var uncontrollable = map.UncontrollableCount;

        var backendFailure = results.FirstOrDefault(r => r.BackendFailed);

        if (controllable.Count == 0)
        {
            if (uncontrollable > 0)
            {
                title = "NOT DARK";
                detail = $"{uncontrollable} lighting device(s) found, none of them controllable";
                return OperationOutcome.Partial;
            }
            title = "NO RGB DETECTED";
            detail = "no RGB-capable devices were found";
            return OperationOutcome.NoDevices;
        }

        if (dark == controllable.Count)
        {
            title = "ALL DARK";
            detail = uncontrollable > 0
                ? $"all {dark} controllable device(s) are off; {uncontrollable} device(s) have no control backend"
                : "all detected RGB devices are off";
            return OperationOutcome.Success;
        }

        if (dark > 0)
        {
            title = "PARTIALLY DARK";
            detail = $"{dark} / {controllable.Count} devices dark, " +
                     $"{failed} device(s) could not be controlled" +
                     (uncontrollable > 0 ? $", {uncontrollable} without a backend" : "");
            return OperationOutcome.Partial;
        }

        title = "CONTROL ERROR";
        detail = backendFailure?.ErrorMessage ?? "no device accepted the off command";
        return OperationOutcome.Failed;
    }

    private static string DescribeNoBackend(CapabilityMap map)
    {
        var installedNotRunning = map.Backends
            .Where(b => b.Availability == BackendAvailability.InstalledNotRunning)
            .Select(b => b.DisplayName)
            .ToList();

        if (installedNotRunning.Count > 0)
            return $"{string.Join(", ", installedNotRunning)} installed but not reachable - start it and rescan";

        var detected = map.Backends
            .Where(b => b.Availability == BackendAvailability.DetectedNoControl)
            .Select(b => b.DisplayName)
            .ToList();

        return detected.Count > 0
            ? $"only detection-only vendor software found ({string.Join(", ", detected)}) - install OpenRGB to control it"
            : "no RGB control backend is available on this system";
    }

    private OperationReport BuildReport(CapabilityMap map, OperationOutcome outcome, string title, string detail,
        TimeSpan duration, int restored = 0)
    {
        var controllable = map.Controllable.ToList();
        return new OperationReport
        {
            Outcome = outcome,
            Title = title,
            Detail = detail,
            TotalControllable = controllable.Count,
            Dark = controllable.Count(d => d.Status == DeviceStatus.Dark),
            Failed = controllable.Count(d => d.Status is DeviceStatus.Failed or DeviceStatus.Partial),
            Unsupported = map.UncontrollableCount,
            SessionHeld = controllable.Count(d => d is { SessionHeld: true, Status: DeviceStatus.Dark }),
            Restored = restored,
            Devices = map.Devices.ToList(),
            Backends = map.Backends.ToList(),
            Duration = duration
        };
    }

    /// <summary>Status without changing anything.</summary>
    public async Task<OperationReport> GetStatusAsync(CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var map = await ScanAsync(null, ct).ConfigureAwait(false);
        var saved = StateStore.Load();

        var controllable = map.Controllable.ToList();
        var dark = controllable.Count(d => d.Status == DeviceStatus.Dark);

        string title, detail;
        OperationOutcome outcome;

        if (controllable.Count == 0 && map.UncontrollableCount == 0)
        {
            outcome = OperationOutcome.NoDevices;
            title = "NO RGB DETECTED";
            detail = "no RGB-capable devices were found";
        }
        else if (!map.AnyBackendAvailable)
        {
            outcome = OperationOutcome.BackendUnavailable;
            title = "BACKEND UNAVAILABLE";
            detail = DescribeNoBackend(map);
        }
        else if (controllable.Count > 0 && dark == controllable.Count)
        {
            outcome = OperationOutcome.Success;
            title = "SYSTEM DARK";
            detail = $"all {dark} controllable device(s) currently report themselves off" +
                     (saved.SystemDark
                         ? $"; last GOING DARK run {saved.CapturedUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss}"
                         : "");
        }
        else if (dark > 0)
        {
            outcome = OperationOutcome.Partial;
            title = "PARTIALLY DARK";
            detail = $"{dark} / {controllable.Count} controllable device(s) currently report themselves off";
        }
        else
        {
            outcome = OperationOutcome.Success;
            title = "READY";
            detail = $"{controllable.Count} controllable device(s), {map.UncontrollableCount} without a backend";
        }

        return BuildReport(map, outcome, title, detail, sw.Elapsed);
    }

    public void Dispose()
    {
        foreach (var b in _backends)
        {
            if (b is IDisposable d)
            {
                try { d.Dispose(); } catch { /* ignored */ }
            }
        }
        _gate.Dispose();
    }
}
