using System.Net.Sockets;
using System.Text.Json.Nodes;
using GoingDark.Core.Abstractions;
using GoingDark.Core.Diagnostics;
using GoingDark.Core.Models;

namespace GoingDark.Core.Backends.OpenRgb;

/// <summary>
/// The primary GOING DARK backend. Talks the real OpenRGB SDK network protocol to a local
/// OpenRGB server; enumerates controllers, zones and LEDs; turns lighting off through whichever
/// mechanism a controller actually supports; and reads the state back to verify it.
/// </summary>
public sealed class OpenRgbBackend : RgbBackendBase
{
    private const string Src = "OpenRGB";
    internal const string RestoreProfileName = "GoingDark_Restore";

    private readonly string _host;
    private readonly int _port;

    private readonly object _sync = new();
    private List<OrgbController> _controllers = [];
    private OpenRgbInstallation? _installation;

    public OpenRgbBackend(string host = "127.0.0.1", int port = OrgbPacket.DefaultPort)
    {
        _host = host;
        _port = port;
        LastStatus = new BackendStatus { BackendId = Id, DisplayName = DisplayName };
    }

    public override string Id => "openrgb";
    public override string DisplayName => "OPENRGB";
    public override int Priority => 0;

    public OpenRgbInstallation? Installation => _installation;

    // ------------------------------------------------------------------ detect

    public override Task<BackendStatus> DetectAsync(CancellationToken ct) => Task.Run(() =>
    {
        var status = new BackendStatus { BackendId = Id, DisplayName = DisplayName };

        _installation = OpenRgbLocator.Find();
        if (_installation is not null)
        {
            status.InstallPath = _installation.ExecutablePath;
            status.VendorProcessRunning = OpenRgbLocator.IsProcessRunning();
        }

        try
        {
            using var client = new OpenRgbClient(_host, _port);
            client.Connect();
            var controllers = client.GetAllControllers();

            lock (_sync) _controllers = controllers;

            status.Availability = BackendAvailability.Available;
            status.DeviceCount = controllers.Count;
            var version = _installation?.Version;
            var versionText = string.IsNullOrWhiteSpace(version) || version.Trim('0', '.').Length == 0
                ? ""
                : $" {version}";
            status.Detail = $"SDK server {_host}:{_port}, protocol v{client.ProtocolVersion}" +
                            (_installation is not null ? $", OpenRGB{versionText}" : "");
            DiagLog.Info(Src, $"SDK server reachable on {_host}:{_port} - {controllers.Count} controller(s), protocol v{client.ProtocolVersion}");
            foreach (var c in controllers)
                DiagLog.Debug(Src, $"  [{c.Index}] {c.Type} \"{c.Name}\" - {c.Zones.Count} zone(s), {c.Leds.Count} LED(s), {c.Modes.Count} mode(s)");
        }
        catch (SocketException)
        {
            lock (_sync) _controllers = [];
            if (_installation is not null)
            {
                status.Availability = BackendAvailability.InstalledNotRunning;
                status.Detail = OpenRgbLocator.IsProcessRunning()
                    ? "OpenRGB is running but its SDK server is off (enable it in OpenRGB > SDK Server)"
                    : $"installed at {_installation.ExecutablePath} - SDK server not running";
                DiagLog.Info(Src, $"installed but SDK server not reachable on {_host}:{_port}");
            }
            else
            {
                status.Availability = BackendAvailability.NotInstalled;
                status.Detail = "OpenRGB not found on this system (optional backend)";
                DiagLog.Info(Src, "not installed");
            }
        }
        catch (Exception ex)
        {
            lock (_sync) _controllers = [];
            status.Availability = BackendAvailability.Error;
            status.ErrorMessage = ex.Message;
            status.Detail = $"SDK handshake failed: {ex.Message}";
            DiagLog.Warn(Src, $"SDK handshake failed: {ex.GetType().Name}: {ex.Message}");
        }

        LastStatus = status;
        return status;
    }, ct);

    // ------------------------------------------------------------------ enumerate

    public override Task<IReadOnlyList<DeviceCapability>> GetDevicesAsync(CancellationToken ct) => Task.Run(() =>
    {
        List<OrgbController> controllers;
        lock (_sync) controllers = _controllers;

        var list = new List<DeviceCapability>(controllers.Count);
        foreach (var c in controllers) list.Add(ToCapability(c));
        return (IReadOnlyList<DeviceCapability>)list;
    }, ct);

    public override Task<IReadOnlyList<RgbZoneInfo>> GetZonesAsync(string deviceId, CancellationToken ct) => Task.Run(() =>
    {
        var index = ParseIndex(deviceId);
        List<OrgbController> controllers;
        lock (_sync) controllers = _controllers;

        var c = controllers.FirstOrDefault(x => x.Index == index);
        if (c is null) return (IReadOnlyList<RgbZoneInfo>)Array.Empty<RgbZoneInfo>();

        return c.Zones
            .Select(z => new RgbZoneInfo
            {
                Name = string.IsNullOrWhiteSpace(z.Name) ? $"Zone {z.Index}" : z.Name,
                Index = z.Index,
                LedCount = (int)z.LedsCount,
                CanTurnOff = DescribeOffStrategy(c) is not null
            })
            .ToList();
    }, ct);

    private DeviceCapability ToCapability(OrgbController c)
    {
        var strategy = DescribeOffStrategy(c);
        var cap = new DeviceCapability
        {
            Id = $"{Id}:{c.Index}",
            BackendId = Id,
            BackendName = DisplayName,
            DeviceName = string.IsNullOrWhiteSpace(c.Name) ? $"Controller {c.Index}" : c.Name,
            Manufacturer = c.Vendor,
            Model = c.Description,
            HardwareId = c.Serial,
            Location = c.Location,
            Kind = MapKind(c.Type),
            BackendHandle = c.Index.ToString(),
            ZoneCount = c.Zones.Count,
            LedCount = c.Leds.Count,
            Supported = strategy is not null,
            CanTurnOff = strategy is not null,
            CanRestore = true,
            Status = EvaluateLiveState(c, strategy),
            Detail = strategy?.Description,
            ErrorMessage = strategy is null
                ? "OpenRGB exposes no off-capable mode for this controller"
                : null,
            Zones = c.Zones.Select(z => new RgbZoneInfo
            {
                Name = string.IsNullOrWhiteSpace(z.Name) ? $"Zone {z.Index}" : z.Name,
                Index = z.Index,
                LedCount = (int)z.LedsCount,
                CanTurnOff = strategy is not null
            }).ToList()
        };
        return cap;
    }

    private static int ParseIndex(string deviceId)
    {
        var idx = deviceId.LastIndexOf(':');
        return idx >= 0 && int.TryParse(deviceId[(idx + 1)..], out var v) ? v : -1;
    }

    internal static RgbDeviceKind MapKind(OrgbDeviceType t) => t switch
    {
        OrgbDeviceType.Motherboard => RgbDeviceKind.Motherboard,
        OrgbDeviceType.Dram => RgbDeviceKind.Dram,
        OrgbDeviceType.Gpu => RgbDeviceKind.Gpu,
        OrgbDeviceType.Cooler => RgbDeviceKind.Cooler,
        OrgbDeviceType.LedStrip => RgbDeviceKind.LedStrip,
        OrgbDeviceType.Keyboard => RgbDeviceKind.Keyboard,
        OrgbDeviceType.Mouse => RgbDeviceKind.Mouse,
        OrgbDeviceType.Mousemat => RgbDeviceKind.MouseMat,
        OrgbDeviceType.Headset or OrgbDeviceType.HeadsetStand => RgbDeviceKind.Headset,
        OrgbDeviceType.MicrophoneStand => RgbDeviceKind.Microphone,
        OrgbDeviceType.Speaker => RgbDeviceKind.Speaker,
        OrgbDeviceType.Light => RgbDeviceKind.Light,
        OrgbDeviceType.Keypad => RgbDeviceKind.Keypad,
        OrgbDeviceType.Storage => RgbDeviceKind.Storage,
        OrgbDeviceType.Case or OrgbDeviceType.GamepadCase => RgbDeviceKind.Case,
        OrgbDeviceType.Accessory => RgbDeviceKind.Accessory,
        OrgbDeviceType.Virtual => RgbDeviceKind.Virtual,
        _ => RgbDeviceKind.Unknown
    };

    // ------------------------------------------------------------------ off strategy

    private enum OffMethod
    {
        DedicatedOffMode,
        PerLedBlack,
        ZeroBrightness,
        ModeSpecificBlack
    }

    private sealed record OffStrategy(OffMethod Method, OrgbMode Mode, string Description);

    /// <summary>
    /// Work out how - if at all - a controller can be turned off, using only what it advertises.
    /// Returns null when nothing it exposes can darken it; the device is then reported UNSUPPORTED
    /// rather than silently counted as a success.
    /// </summary>
    private static OffStrategy? DescribeOffStrategy(OrgbController c)
    {
        if (c.Modes.Count == 0) return null;

        var offMode = c.FindMode("Off", "Direct Off", "None", "Turn Off");
        if (offMode is not null)
            return new OffStrategy(OffMethod.DedicatedOffMode, offMode, $"off via \"{offMode.Name}\" mode");

        if (c.Leds.Count > 0)
        {
            var perLed = c.FindMode("Direct") ?? c.FindMode("Custom") ?? c.FindMode("Static")
                         ?? c.Modes.FirstOrDefault(m => m.HasPerLedColor);
            if (perLed is not null && perLed.HasPerLedColor)
                return new OffStrategy(OffMethod.PerLedBlack, perLed, $"off via \"{perLed.Name}\" mode, LEDs set to black");
        }

        var current = c.CurrentMode;
        if (current is not null && current.HasBrightness && current.BrightnessMax > current.BrightnessMin)
            return new OffStrategy(OffMethod.ZeroBrightness, current, $"off via \"{current.Name}\" brightness {current.BrightnessMin}");

        if (current is not null && current.HasModeSpecificColor && current.Colors.Count > 0)
            return new OffStrategy(OffMethod.ModeSpecificBlack, current, $"off via \"{current.Name}\" mode colours set to black");

        return null;
    }

    /// <summary>
    /// Read whether a controller is dark right now, straight from what it reports. This is what
    /// makes a fresh --status or a relaunch of the UI truthful instead of trusting a saved flag.
    /// </summary>
    private static DeviceStatus EvaluateLiveState(OrgbController c, OffStrategy? strategy)
    {
        if (strategy is null) return DeviceStatus.Unsupported;

        var mode = c.CurrentMode;
        if (mode is null) return DeviceStatus.Ready;

        if (string.Equals(mode.Name.Trim(), "Off", StringComparison.OrdinalIgnoreCase))
            return DeviceStatus.Dark;

        if (mode.HasPerLedColor && c.Leds.Count > 0 && c.AllLedsBlack)
            return DeviceStatus.Dark;

        if (mode.HasBrightness && mode.BrightnessMax > 0 && mode.Brightness == 0)
            return DeviceStatus.Dark;

        if (mode.HasModeSpecificColor && mode.Colors.Count > 0 &&
            mode.Colors.All(x => (x & 0x00FFFFFF) == 0))
            return DeviceStatus.Dark;

        return DeviceStatus.Ready;
    }

    // ------------------------------------------------------------------ capture

    public override Task<BackendSnapshot?> CaptureStateAsync(CancellationToken ct) => Task.Run<BackendSnapshot?>(() =>
    {
        try
        {
            using var client = new OpenRgbClient(_host, _port);
            client.Connect();
            var controllers = client.GetAllControllers();
            lock (_sync) _controllers = controllers;

            var savedProfile = TrySaveServerProfile(client);
            var snapshot = BuildSnapshot(client, controllers, savedProfile);
            DiagLog.Info(Src, savedProfile is null
                ? $"captured state of {controllers.Count} controller(s)"
                : $"captured state of {controllers.Count} controller(s) and saved server profile \"{savedProfile}\"");
            return snapshot;
        }
        catch (Exception ex)
        {
            DiagLog.Warn(Src, $"state capture failed: {ex.GetType().Name}: {ex.Message}");
            return null;
        }
    }, ct);

    private static string? TrySaveServerProfile(OpenRgbClient client)
    {
        if (!client.SupportsProfiles) return null;
        try
        {
            var existing = client.GetProfileList();
            if (existing.Contains(RestoreProfileName, StringComparer.OrdinalIgnoreCase))
                client.DeleteProfile(RestoreProfileName);

            client.SaveProfile(RestoreProfileName);

            // The server acknowledges nothing, so confirm by listing profiles again.
            var after = client.GetProfileList();
            return after.Contains(RestoreProfileName, StringComparer.OrdinalIgnoreCase)
                ? RestoreProfileName
                : null;
        }
        catch (Exception ex)
        {
            DiagLog.Debug(Src, $"server profile save unavailable: {ex.Message}");
            return null;
        }
    }

    private BackendSnapshot BuildSnapshot(OpenRgbClient client, List<OrgbController> controllers, string? profile)
    {
        var devices = new JsonArray();
        var partial = false;

        foreach (var c in controllers)
        {
            var mode = c.CurrentMode;
            if (mode is null) partial = true;

            devices.Add(new JsonObject
            {
                ["index"] = c.Index,
                ["name"] = c.Name,
                ["serial"] = c.Serial,
                ["location"] = c.Location,
                ["activeMode"] = c.ActiveMode,
                ["ledCount"] = c.Leds.Count,
                ["mode"] = mode is null ? null : ModeToJson(mode),
                ["colors"] = new JsonArray(c.Colors.Select(x => (JsonNode)JsonValue.Create(x)!).ToArray())
            });
        }

        return new BackendSnapshot
        {
            BackendId = Id,
            Data = new JsonObject
            {
                ["protocol"] = client.ProtocolVersion,
                ["profile"] = profile,
                ["devices"] = devices
            },
            Partial = partial,
            Note = profile is null
                ? "per-device mode and colour state captured"
                : $"server profile \"{profile}\" plus per-device state captured"
        };
    }

    private static JsonObject ModeToJson(OrgbMode m) => new()
    {
        ["index"] = m.Index,
        ["name"] = m.Name,
        ["value"] = m.Value,
        ["flags"] = (uint)m.Flags,
        ["speedMin"] = m.SpeedMin,
        ["speedMax"] = m.SpeedMax,
        ["brightnessMin"] = m.BrightnessMin,
        ["brightnessMax"] = m.BrightnessMax,
        ["colorsMin"] = m.ColorsMin,
        ["colorsMax"] = m.ColorsMax,
        ["speed"] = m.Speed,
        ["brightness"] = m.Brightness,
        ["direction"] = m.Direction,
        ["colorMode"] = (uint)m.ColorMode,
        ["colors"] = new JsonArray(m.Colors.Select(x => (JsonNode)JsonValue.Create(x)!).ToArray())
    };

    private static OrgbMode? ModeFromJson(JsonNode? node)
    {
        if (node is not JsonObject o) return null;
        var m = new OrgbMode
        {
            Index = o["index"]?.GetValue<int>() ?? 0,
            Name = o["name"]?.GetValue<string>() ?? "",
            Value = o["value"]?.GetValue<int>() ?? 0,
            Flags = (OrgbModeFlags)(o["flags"]?.GetValue<uint>() ?? 0),
            SpeedMin = o["speedMin"]?.GetValue<uint>() ?? 0,
            SpeedMax = o["speedMax"]?.GetValue<uint>() ?? 0,
            BrightnessMin = o["brightnessMin"]?.GetValue<uint>() ?? 0,
            BrightnessMax = o["brightnessMax"]?.GetValue<uint>() ?? 0,
            ColorsMin = o["colorsMin"]?.GetValue<uint>() ?? 0,
            ColorsMax = o["colorsMax"]?.GetValue<uint>() ?? 0,
            Speed = o["speed"]?.GetValue<uint>() ?? 0,
            Brightness = o["brightness"]?.GetValue<uint>() ?? 0,
            Direction = o["direction"]?.GetValue<uint>() ?? 0,
            ColorMode = (OrgbColorMode)(o["colorMode"]?.GetValue<uint>() ?? 0)
        };
        if (o["colors"] is JsonArray arr)
            foreach (var c in arr) m.Colors.Add(c?.GetValue<uint>() ?? 0);
        return m;
    }

    // ------------------------------------------------------------------ go dark

    public override Task<BackendOperationResult> SetOffAsync(CancellationToken ct) => Task.Run(() =>
    {
        var result = new BackendOperationResult { BackendId = Id };

        OpenRgbClient? client = null;
        try
        {
            client = new OpenRgbClient(_host, _port);
            client.Connect();
        }
        catch (Exception ex)
        {
            client?.Dispose();
            result.BackendFailed = true;
            result.ErrorMessage = ex is SocketException
                ? "OpenRGB SDK server is not reachable"
                : $"OpenRGB connection failed: {ex.Message}";
            DiagLog.Warn(Src, result.ErrorMessage);
            return result;
        }

        using (client)
        {
            List<OrgbController> controllers;
            try
            {
                controllers = client.GetAllControllers();
                lock (_sync) _controllers = controllers;
            }
            catch (Exception ex)
            {
                result.BackendFailed = true;
                result.ErrorMessage = $"controller enumeration failed: {ex.Message}";
                DiagLog.Error(Src, result.ErrorMessage);
                return result;
            }

            DiagLog.Info(Src, $"turning off {controllers.Count} controller(s)");

            foreach (var c in controllers)
            {
                ct.ThrowIfCancellationRequested();
                var deviceId = $"{Id}:{c.Index}";
                var strategy = DescribeOffStrategy(c);

                if (strategy is null)
                {
                    result.DevicesUnsupported++;
                    result.Devices[deviceId] = new DeviceOperationResult
                    {
                        DeviceId = deviceId,
                        Status = DeviceStatus.Unsupported,
                        ErrorMessage = "no off-capable mode exposed by OpenRGB"
                    };
                    DiagLog.Info(Src, $"  {c.Name} -> UNSUPPORTED (no off-capable mode)");
                    continue;
                }

                result.DevicesAttempted++;
                var deviceResult = ApplyOff(client, c, strategy);
                result.Devices[deviceId] = deviceResult;

                switch (deviceResult.Status)
                {
                    case DeviceStatus.Dark:
                        result.DevicesSucceeded++;
                        DiagLog.Info(Src, $"  {c.Name} -> DARK ({deviceResult.Detail})");
                        break;
                    case DeviceStatus.Partial:
                        result.DevicesFailed++;
                        DiagLog.Warn(Src, $"  {c.Name} -> PARTIAL ({deviceResult.ErrorMessage})");
                        break;
                    default:
                        result.DevicesFailed++;
                        DiagLog.Warn(Src, $"  {c.Name} -> FAILED ({deviceResult.ErrorMessage})");
                        break;
                }
            }
        }

        return result;
    }, ct);

    private DeviceOperationResult ApplyOff(OpenRgbClient client, OrgbController c, OffStrategy strategy)
    {
        var deviceId = $"{Id}:{c.Index}";
        var result = new DeviceOperationResult { DeviceId = deviceId, Detail = strategy.Description };

        try
        {
            switch (strategy.Method)
            {
                case OffMethod.DedicatedOffMode:
                {
                    var mode = strategy.Mode.Clone();
                    if (mode.HasBrightness) mode.Brightness = mode.BrightnessMin;
                    client.UpdateMode(c.Index, mode.Index, mode);
                    break;
                }

                case OffMethod.PerLedBlack:
                {
                    if (strategy.Mode.Index != c.ActiveMode)
                    {
                        var mode = strategy.Mode.Clone();
                        // Keep brightness where the user had it; the LEDs themselves go black.
                        for (var i = 0; i < mode.Colors.Count; i++) mode.Colors[i] = OrgbColor.Black;
                        client.UpdateMode(c.Index, mode.Index, mode);
                    }
                    var black = new uint[c.Leds.Count];
                    client.UpdateLeds(c.Index, black);
                    break;
                }

                case OffMethod.ZeroBrightness:
                {
                    var mode = strategy.Mode.Clone();
                    mode.Brightness = mode.BrightnessMin;
                    client.UpdateMode(c.Index, mode.Index, mode);
                    break;
                }

                case OffMethod.ModeSpecificBlack:
                {
                    var mode = strategy.Mode.Clone();
                    for (var i = 0; i < mode.Colors.Count; i++) mode.Colors[i] = OrgbColor.Black;
                    if (mode.HasBrightness) mode.Brightness = mode.BrightnessMin;
                    client.UpdateMode(c.Index, mode.Index, mode);
                    break;
                }
            }
        }
        catch (Exception ex)
        {
            result.Status = DeviceStatus.Failed;
            result.ErrorMessage = $"{ex.GetType().Name}: {ex.Message}";
            return result;
        }

        // Verify against what the controller reports back.
        try
        {
            var after = client.GetController(c.Index);
            var verified = strategy.Method switch
            {
                OffMethod.DedicatedOffMode =>
                    after.CurrentMode is not null &&
                    string.Equals(after.CurrentMode.Name, strategy.Mode.Name, StringComparison.OrdinalIgnoreCase),
                OffMethod.PerLedBlack => after.AllLedsBlack,
                OffMethod.ZeroBrightness =>
                    after.CurrentMode is not null && after.CurrentMode.Brightness == strategy.Mode.BrightnessMin,
                OffMethod.ModeSpecificBlack =>
                    after.CurrentMode is not null && after.CurrentMode.Colors.All(x => (x & 0x00FFFFFF) == 0),
                _ => false
            };

            result.Verified = verified;
            if (verified)
            {
                result.Status = DeviceStatus.Dark;
                result.Detail = strategy.Description + ", verified";
            }
            else
            {
                // We could read the controller back and it is not in the state we asked for.
                // That is a partial result, not a success.
                result.Status = DeviceStatus.Partial;
                result.Detail = strategy.Description;
                result.ErrorMessage = "the controller accepted the command but still reports itself lit";
                DiagLog.Debug(Src, $"  {c.Name}: read-back did not confirm the requested state");
            }
        }
        catch (Exception ex)
        {
            // The command went out without error; we simply could not read the state back.
            result.Status = DeviceStatus.Dark;
            result.Verified = false;
            result.Detail = strategy.Description + ", not verifiable";
            DiagLog.Debug(Src, $"  {c.Name}: verification read failed ({ex.GetType().Name})");
        }

        return result;
    }

    // ------------------------------------------------------------------ restore

    public override Task<BackendOperationResult> SetOnAsync(BackendSnapshot? snapshot, CancellationToken ct) => Task.Run(() =>
    {
        var result = new BackendOperationResult { BackendId = Id };

        if (snapshot?.Data is not JsonObject data)
        {
            result.RestoreLimited = true;
            result.ErrorMessage = "no saved OpenRGB state to restore";
            DiagLog.Warn(Src, result.ErrorMessage);
            return result;
        }

        OpenRgbClient? client = null;
        try
        {
            client = new OpenRgbClient(_host, _port);
            client.Connect();
        }
        catch (Exception ex)
        {
            client?.Dispose();
            result.BackendFailed = true;
            result.ErrorMessage = ex is SocketException
                ? "OpenRGB SDK server is not reachable"
                : $"OpenRGB connection failed: {ex.Message}";
            return result;
        }

        using (client)
        {
            var profile = data["profile"]?.GetValue<string>();
            if (!string.IsNullOrEmpty(profile) && client.SupportsProfiles)
            {
                try
                {
                    if (client.GetProfileList().Contains(profile, StringComparer.OrdinalIgnoreCase))
                    {
                        client.LoadProfile(profile);
                        DiagLog.Info(Src, $"loaded server profile \"{profile}\"");
                        var restored = VerifyProfileRestore(client, data, result);
                        if (restored) return result;
                        DiagLog.Info(Src, "profile restore incomplete, falling back to per-device restore");
                    }
                }
                catch (Exception ex)
                {
                    DiagLog.Debug(Src, $"profile restore failed: {ex.Message}");
                }
            }

            RestorePerDevice(client, data, result);
        }

        return result;
    }, ct);

    private bool VerifyProfileRestore(OpenRgbClient client, JsonObject data, BackendOperationResult result)
    {
        if (data["devices"] is not JsonArray devices || devices.Count == 0) return false;

        var allMatch = true;
        foreach (var node in devices)
        {
            if (node is not JsonObject d) continue;
            var index = d["index"]?.GetValue<int>() ?? -1;
            var wantedMode = d["activeMode"]?.GetValue<int>() ?? -1;
            var deviceId = $"{Id}:{index}";

            try
            {
                var after = client.GetController(index);

                // Devices GOING DARK never touched are not ours to claim credit for.
                if (DescribeOffStrategy(after) is null)
                {
                    result.Devices[deviceId] = new DeviceOperationResult
                    {
                        DeviceId = deviceId,
                        Status = DeviceStatus.Unsupported,
                        ErrorMessage = "no off-capable mode exposed by OpenRGB"
                    };
                    continue;
                }

                var ok = after.ActiveMode == wantedMode;
                allMatch &= ok;
                result.DevicesAttempted++;
                if (ok) result.DevicesSucceeded++; else result.DevicesFailed++;
                result.Devices[deviceId] = new DeviceOperationResult
                {
                    DeviceId = deviceId,
                    Status = ok ? DeviceStatus.Restored : DeviceStatus.Partial,
                    Verified = ok,
                    Detail = ok ? "restored from OpenRGB profile" : "profile did not restore the previous mode"
                };
            }
            catch
            {
                allMatch = false;
            }
        }

        if (!allMatch)
        {
            result.Devices.Clear();
            result.DevicesAttempted = 0;
            result.DevicesSucceeded = 0;
            result.DevicesFailed = 0;
        }
        return allMatch;
    }

    private void RestorePerDevice(OpenRgbClient client, JsonObject data, BackendOperationResult result)
    {
        if (data["devices"] is not JsonArray devices)
        {
            result.RestoreLimited = true;
            result.ErrorMessage = "saved state contained no devices";
            return;
        }

        List<OrgbController> live;
        try
        {
            live = client.GetAllControllers();
            lock (_sync) _controllers = live;
        }
        catch (Exception ex)
        {
            result.BackendFailed = true;
            result.ErrorMessage = $"controller enumeration failed: {ex.Message}";
            return;
        }

        foreach (var node in devices)
        {
            if (node is not JsonObject d) continue;

            var index = d["index"]?.GetValue<int>() ?? -1;
            var name = d["name"]?.GetValue<string>() ?? "";
            var deviceId = $"{Id}:{index}";

            var controller = live.FirstOrDefault(x => x.Index == index && x.Name == name)
                             ?? live.FirstOrDefault(x => x.Name == name);
            if (controller is null)
            {
                result.RestoreLimited = true;
                result.DevicesFailed++;
                result.Devices[deviceId] = new DeviceOperationResult
                {
                    DeviceId = deviceId,
                    Status = DeviceStatus.Unknown,
                    ErrorMessage = $"\"{name}\" is no longer present"
                };
                continue;
            }

            if (DescribeOffStrategy(controller) is null)
            {
                result.Devices[deviceId] = new DeviceOperationResult
                {
                    DeviceId = deviceId,
                    Status = DeviceStatus.Unsupported,
                    ErrorMessage = "no off-capable mode exposed by OpenRGB"
                };
                continue;
            }

            var mode = ModeFromJson(d["mode"]);
            if (mode is null)
            {
                result.RestoreLimited = true;
                result.DevicesFailed++;
                result.Devices[deviceId] = new DeviceOperationResult
                {
                    DeviceId = deviceId,
                    Status = DeviceStatus.Partial,
                    ErrorMessage = "no saved mode for this device"
                };
                continue;
            }

            result.DevicesAttempted++;
            try
            {
                client.UpdateMode(controller.Index, mode.Index, mode);

                if (mode.HasPerLedColor && d["colors"] is JsonArray colorArray && colorArray.Count > 0)
                {
                    var colors = colorArray.Select(x => x?.GetValue<uint>() ?? 0).ToArray();
                    if (colors.Length == controller.Leds.Count)
                    {
                        client.UpdateLeds(controller.Index, colors);
                    }
                    else
                    {
                        result.RestoreLimited = true;
                        DiagLog.Debug(Src, $"  {controller.Name}: LED count changed ({colors.Length} saved, {controller.Leds.Count} now) - colours not restored");
                    }
                }

                result.DevicesSucceeded++;
                result.Devices[deviceId] = new DeviceOperationResult
                {
                    DeviceId = deviceId,
                    Status = DeviceStatus.Restored,
                    Detail = $"restored \"{mode.Name}\" mode"
                };
                DiagLog.Info(Src, $"  {controller.Name} -> RESTORED (\"{mode.Name}\")");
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
                DiagLog.Warn(Src, $"  {controller.Name} -> RESTORE FAILED: {ex.Message}");
            }
        }
    }
}
