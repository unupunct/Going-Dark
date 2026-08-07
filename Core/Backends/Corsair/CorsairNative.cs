using System.Runtime.InteropServices;
using GoingDark.Core.Diagnostics;

namespace GoingDark.Core.Backends.Corsair;

/// <summary>
/// Thin binding over the public Corsair iCUE SDK v4 (iCUESDK.h). The library is loaded
/// dynamically at run time from an existing iCUE installation - GOING DARK never ships or
/// downloads Corsair binaries. If the library, or any export it needs, is missing the binding
/// simply reports itself unavailable.
/// </summary>
internal static unsafe class CorsairNative
{
    private const string Src = "iCUE";

    public const int CorsairStringSizeM = 128;
    public const int CorsairDeviceIdMax = 128;
    public const int CorsairDeviceCountMax = 64;
    public const int CorsairDeviceLedCountMax = 512;

    public enum CorsairError
    {
        Success = 0,
        NotConnected = 1,
        NoControl = 2,
        IncompatibleProtocol = 3,
        InvalidArguments = 4,
        InvalidOperation = 5,
        DeviceNotFound = 6,
        NotAllowed = 7
    }

    public enum CorsairSessionState
    {
        Invalid = 0,
        Closed = 1,
        Connecting = 2,
        Timeout = 3,
        ConnectionRefused = 4,
        ConnectionLost = 5,
        Connected = 6
    }

    [Flags]
    public enum CorsairDeviceType : uint
    {
        Unknown = 0x0000,
        Keyboard = 0x0001,
        Mouse = 0x0002,
        Mousemat = 0x0004,
        Headset = 0x0008,
        HeadsetStand = 0x0010,
        FanLedController = 0x0020,
        LedController = 0x0040,
        MemoryModule = 0x0080,
        Cooler = 0x0100,
        Motherboard = 0x0200,
        GraphicsCard = 0x0400,
        Touchbar = 0x0800,
        GameController = 0x1000,
        All = 0xFFFFFFFF
    }

    public enum CorsairAccessLevel
    {
        Shared = 0,
        ExclusiveLightingControl = 1,
        ExclusiveKeyEventsListening = 2,
        ExclusiveLightingControlAndKeyEventsListening = 3
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct CorsairVersion
    {
        public int Major;
        public int Minor;
        public int Patch;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct CorsairSessionDetails
    {
        public CorsairVersion ClientVersion;
        public CorsairVersion ServerVersion;
        public CorsairVersion ServerHostVersion;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct CorsairSessionStateChanged
    {
        public int State;
        public CorsairSessionDetails Details;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct CorsairDeviceInfo
    {
        public int Type;
        public fixed byte Id[CorsairDeviceIdMax];
        public fixed byte Serial[CorsairStringSizeM];
        public fixed byte Model[CorsairStringSizeM];
        public int LedCount;
        public int ChannelCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct CorsairDeviceFilter
    {
        public int DeviceTypeMask;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct CorsairLedPosition
    {
        public ulong Id;
        public double Cx;
        public double Cy;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct CorsairLedColor
    {
        public ulong Id;
        public byte R;
        public byte G;
        public byte B;
        public byte A;
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    public delegate void SessionStateChangedHandler(IntPtr context, IntPtr eventData);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int ConnectFn(IntPtr onStateChanged, IntPtr context);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int DisconnectFn();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int GetDevicesFn(ref CorsairDeviceFilter filter, int sizeMax, IntPtr devices, out int size);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int GetLedPositionsFn(byte[] deviceId, int sizeMax, IntPtr positions, out int size);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int SetLedColorsFn(byte[] deviceId, int size, IntPtr colors);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int RequestControlFn(byte[] deviceId, int accessLevel);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int ReleaseControlFn(byte[] deviceId);

    private static IntPtr _library;
    private static ConnectFn? _connect;
    private static DisconnectFn? _disconnect;
    private static GetDevicesFn? _getDevices;
    private static GetLedPositionsFn? _getLedPositions;
    private static SetLedColorsFn? _setLedColors;
    private static RequestControlFn? _requestControl;
    private static ReleaseControlFn? _releaseControl;

    public static bool IsLoaded => _library != IntPtr.Zero;
    public static string? LibraryPath { get; private set; }
    public static string? LoadError { get; private set; }

    private static readonly string[] LibraryNames =
    [
        "iCUESDK.x64_2019.dll",
        "iCUESDK_2019.dll",
        "iCUESDK.dll"
    ];

    public static IEnumerable<string> CandidateDirectories()
    {
        var pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);

        foreach (var root in new[] { pf, pf86 })
        {
            if (string.IsNullOrEmpty(root)) continue;
            yield return Path.Combine(root, "Corsair", "CORSAIR iCUE 5 Software");
            yield return Path.Combine(root, "Corsair", "CORSAIR iCUE 4 Software");
            yield return Path.Combine(root, "Corsair", "CORSAIR iCUE Software");
            yield return Path.Combine(root, "Corsair", "Corsair Utility Engine");
        }

        // A user may also drop the redistributable SDK next to GOING-DARK.exe.
        yield return AppPaths.ExecutableDirectory;
    }

    public static bool TryLoad()
    {
        if (IsLoaded) return true;

        foreach (var dir in CandidateDirectories())
        {
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) continue;

            foreach (var name in LibraryNames)
            {
                var path = Path.Combine(dir, name);
                if (!File.Exists(path)) continue;

                try
                {
                    if (!NativeLibrary.TryLoad(path, out var handle)) continue;

                    if (!Bind(handle, out var missing))
                    {
                        NativeLibrary.Free(handle);
                        LoadError = $"{name} is present but export \"{missing}\" is missing (unsupported SDK version)";
                        DiagLog.Warn(Src, LoadError);
                        continue;
                    }

                    _library = handle;
                    LibraryPath = path;
                    LoadError = null;
                    DiagLog.Info(Src, $"loaded Corsair iCUE SDK from {path}");
                    return true;
                }
                catch (Exception ex)
                {
                    LoadError = $"{name}: {ex.GetType().Name}: {ex.Message}";
                    DiagLog.Debug(Src, LoadError);
                }
            }
        }

        LoadError ??= "iCUE SDK library not found";
        return false;
    }

    private static bool Bind(IntPtr handle, out string missing)
    {
        missing = "";
        if (!TryGet<ConnectFn>(handle, "CorsairConnect", out _connect, ref missing)) return false;
        if (!TryGet<DisconnectFn>(handle, "CorsairDisconnect", out _disconnect, ref missing)) return false;
        if (!TryGet<GetDevicesFn>(handle, "CorsairGetDevices", out _getDevices, ref missing)) return false;
        if (!TryGet<GetLedPositionsFn>(handle, "CorsairGetLedPositions", out _getLedPositions, ref missing)) return false;
        if (!TryGet<SetLedColorsFn>(handle, "CorsairSetLedColors", out _setLedColors, ref missing)) return false;
        // Control request/release are optional; shared-layer writes still work without them.
        TryGet<RequestControlFn>(handle, "CorsairRequestControl", out _requestControl, ref missing);
        TryGet<ReleaseControlFn>(handle, "CorsairReleaseControl", out _releaseControl, ref missing);
        missing = "";
        return true;
    }

    private static bool TryGet<T>(IntPtr handle, string name, out T? fn, ref string missing) where T : Delegate
    {
        if (NativeLibrary.TryGetExport(handle, name, out var addr) && addr != IntPtr.Zero)
        {
            fn = Marshal.GetDelegateForFunctionPointer<T>(addr);
            return true;
        }
        fn = null;
        missing = name;
        return false;
    }

    public static CorsairError Connect(IntPtr handler) =>
        (CorsairError)(_connect?.Invoke(handler, IntPtr.Zero) ?? (int)CorsairError.NotConnected);

    public static CorsairError Disconnect() =>
        (CorsairError)(_disconnect?.Invoke() ?? (int)CorsairError.NotConnected);

    public static CorsairError GetDevices(CorsairDeviceType mask, out List<DeviceRecord> devices)
    {
        devices = [];
        if (_getDevices is null) return CorsairError.NotConnected;

        var filter = new CorsairDeviceFilter { DeviceTypeMask = unchecked((int)mask) };
        var structSize = sizeof(CorsairDeviceInfo);
        var buffer = Marshal.AllocHGlobal(structSize * CorsairDeviceCountMax);
        try
        {
            var err = (CorsairError)_getDevices(ref filter, CorsairDeviceCountMax, buffer, out var count);
            if (err != CorsairError.Success) return err;

            var ptr = (CorsairDeviceInfo*)buffer;
            for (var i = 0; i < count && i < CorsairDeviceCountMax; i++)
            {
                var info = ptr[i];
                devices.Add(new DeviceRecord(
                    ReadFixed(info.Id, CorsairDeviceIdMax),
                    ReadFixed(info.Serial, CorsairStringSizeM),
                    ReadFixed(info.Model, CorsairStringSizeM),
                    (CorsairDeviceType)(uint)info.Type,
                    info.LedCount,
                    info.ChannelCount));
            }
            return CorsairError.Success;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static string ReadFixed(byte* start, int max)
    {
        var len = 0;
        while (len < max && start[len] != 0) len++;
        return len == 0 ? "" : System.Text.Encoding.UTF8.GetString(start, len);
    }

    public static CorsairError GetLedIds(string deviceId, int ledCountHint, out List<ulong> ledIds)
    {
        ledIds = [];
        if (_getLedPositions is null) return CorsairError.NotConnected;

        var idBytes = ToDeviceId(deviceId);
        var max = Math.Clamp(ledCountHint > 0 ? ledCountHint : CorsairDeviceLedCountMax, 1, CorsairDeviceLedCountMax);
        var buffer = Marshal.AllocHGlobal(sizeof(CorsairLedPosition) * max);
        try
        {
            var err = (CorsairError)_getLedPositions(idBytes, max, buffer, out var count);
            if (err != CorsairError.Success) return err;

            var ptr = (CorsairLedPosition*)buffer;
            for (var i = 0; i < count && i < max; i++) ledIds.Add(ptr[i].Id);
            return CorsairError.Success;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    public static CorsairError SetLedColors(string deviceId, IReadOnlyList<ulong> ledIds, byte r, byte g, byte b)
    {
        if (_setLedColors is null) return CorsairError.NotConnected;
        if (ledIds.Count == 0) return CorsairError.InvalidArguments;

        var idBytes = ToDeviceId(deviceId);
        var buffer = Marshal.AllocHGlobal(sizeof(CorsairLedColor) * ledIds.Count);
        try
        {
            var ptr = (CorsairLedColor*)buffer;
            for (var i = 0; i < ledIds.Count; i++)
            {
                ptr[i] = new CorsairLedColor { Id = ledIds[i], R = r, G = g, B = b, A = 255 };
            }
            return (CorsairError)_setLedColors(idBytes, ledIds.Count, buffer);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    public static CorsairError RequestControl(string deviceId, CorsairAccessLevel level) =>
        _requestControl is null
            ? CorsairError.NotAllowed
            : (CorsairError)_requestControl(ToDeviceId(deviceId), (int)level);

    public static CorsairError ReleaseControl(string deviceId) =>
        _releaseControl is null
            ? CorsairError.NotAllowed
            : (CorsairError)_releaseControl(ToDeviceId(deviceId));

    private static byte[] ToDeviceId(string deviceId)
    {
        var buffer = new byte[CorsairDeviceIdMax];
        var bytes = System.Text.Encoding.UTF8.GetBytes(deviceId);
        Array.Copy(bytes, buffer, Math.Min(bytes.Length, CorsairDeviceIdMax - 1));
        return buffer;
    }

    public sealed record DeviceRecord(
        string Id,
        string Serial,
        string Model,
        CorsairDeviceType Type,
        int LedCount,
        int ChannelCount);
}
