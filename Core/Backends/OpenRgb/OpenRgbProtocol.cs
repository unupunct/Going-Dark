using System.Buffers.Binary;
using System.Text;

namespace GoingDark.Core.Backends.OpenRgb;

/// <summary>
/// OpenRGB SDK network protocol constants.
/// Reference: OpenRGB/Documentation/OpenRGBSDK.md (CalcProgrammer1/OpenRGB).
/// </summary>
internal static class OrgbPacket
{
    public const uint RequestControllerCount = 0;
    public const uint RequestControllerData = 1;
    public const uint RequestProtocolVersion = 40;
    public const uint SetClientName = 50;
    public const uint DeviceListUpdated = 100;

    public const uint ProfileGetList = 150;
    public const uint ProfileSave = 151;
    public const uint ProfileLoad = 152;
    public const uint ProfileDelete = 153;

    public const uint RgbControllerResizeZone = 1000;
    public const uint RgbControllerUpdateLeds = 1050;
    public const uint RgbControllerUpdateZoneLeds = 1051;
    public const uint RgbControllerUpdateSingleLed = 1052;
    public const uint RgbControllerSetCustomMode = 1100;
    public const uint RgbControllerUpdateMode = 1101;
    public const uint RgbControllerSaveMode = 1102;

    public static readonly byte[] Magic = "ORGB"u8.ToArray();
    public const int HeaderSize = 16;
    public const ushort DefaultPort = 6742;

    /// <summary>
    /// Highest protocol version this client speaks. Deliberately capped at 3: it is the
    /// last version whose controller block has no segment / flag / configuration fields,
    /// it still carries per-mode brightness (needed to save and restore state), and every
    /// OpenRGB release from 0.8 onwards serialises down to it for us.
    /// </summary>
    public const uint ClientProtocolVersion = 3;
}

[Flags]
internal enum OrgbModeFlags : uint
{
    None = 0,
    HasSpeed = 1u << 0,
    HasDirectionLr = 1u << 1,
    HasDirectionUd = 1u << 2,
    HasDirectionHv = 1u << 3,
    HasBrightness = 1u << 4,
    HasPerLedColor = 1u << 5,
    HasModeSpecificColor = 1u << 6,
    HasRandomColor = 1u << 7,
    ManualSave = 1u << 8,
    AutomaticSave = 1u << 9
}

internal enum OrgbColorMode : uint
{
    None = 0,
    PerLed = 1,
    ModeSpecific = 2,
    Random = 3
}

/// <summary>OpenRGB device_type enumeration.</summary>
internal enum OrgbDeviceType
{
    Motherboard = 0,
    Dram = 1,
    Gpu = 2,
    Cooler = 3,
    LedStrip = 4,
    Keyboard = 5,
    Mouse = 6,
    Mousemat = 7,
    Headset = 8,
    HeadsetStand = 9,
    GamepadCase = 10,
    Light = 11,
    Speaker = 12,
    Virtual = 13,
    Storage = 14,
    Case = 15,
    MicrophoneStand = 16,
    Accessory = 17,
    Keypad = 18,
    Unknown = 19
}

internal sealed class OrgbMode
{
    public int Index { get; set; }
    public string Name { get; set; } = "";
    public int Value { get; set; }
    public OrgbModeFlags Flags { get; set; }
    public uint SpeedMin { get; set; }
    public uint SpeedMax { get; set; }
    public uint BrightnessMin { get; set; }
    public uint BrightnessMax { get; set; }
    public uint ColorsMin { get; set; }
    public uint ColorsMax { get; set; }
    public uint Speed { get; set; }
    public uint Brightness { get; set; }
    public uint Direction { get; set; }
    public OrgbColorMode ColorMode { get; set; }
    public List<uint> Colors { get; set; } = new();

    public bool HasPerLedColor => Flags.HasFlag(OrgbModeFlags.HasPerLedColor);
    public bool HasModeSpecificColor => Flags.HasFlag(OrgbModeFlags.HasModeSpecificColor);
    public bool HasBrightness => Flags.HasFlag(OrgbModeFlags.HasBrightness);

    public OrgbMode Clone() => new()
    {
        Index = Index,
        Name = Name,
        Value = Value,
        Flags = Flags,
        SpeedMin = SpeedMin,
        SpeedMax = SpeedMax,
        BrightnessMin = BrightnessMin,
        BrightnessMax = BrightnessMax,
        ColorsMin = ColorsMin,
        ColorsMax = ColorsMax,
        Speed = Speed,
        Brightness = Brightness,
        Direction = Direction,
        ColorMode = ColorMode,
        Colors = new List<uint>(Colors)
    };
}

internal sealed class OrgbZone
{
    public int Index { get; set; }
    public string Name { get; set; } = "";
    public int Type { get; set; }
    public uint LedsMin { get; set; }
    public uint LedsMax { get; set; }
    public uint LedsCount { get; set; }
    public uint MatrixHeight { get; set; }
    public uint MatrixWidth { get; set; }
}

internal sealed class OrgbLed
{
    public string Name { get; set; } = "";
    public uint Value { get; set; }
}

internal sealed class OrgbController
{
    public int Index { get; set; }
    public OrgbDeviceType Type { get; set; }
    public string Name { get; set; } = "";
    public string Vendor { get; set; } = "";
    public string Description { get; set; } = "";
    public string Version { get; set; } = "";
    public string Serial { get; set; } = "";
    public string Location { get; set; } = "";
    public int ActiveMode { get; set; }
    public List<OrgbMode> Modes { get; set; } = new();
    public List<OrgbZone> Zones { get; set; } = new();
    public List<OrgbLed> Leds { get; set; } = new();
    public List<uint> Colors { get; set; } = new();

    public OrgbMode? CurrentMode =>
        ActiveMode >= 0 && ActiveMode < Modes.Count ? Modes[ActiveMode] : null;

    public OrgbMode? FindMode(params string[] names)
    {
        foreach (var wanted in names)
        {
            foreach (var m in Modes)
            {
                if (string.Equals(m.Name.Trim(), wanted, StringComparison.OrdinalIgnoreCase))
                    return m;
            }
        }
        return null;
    }

    /// <summary>True when every LED colour the controller reports is black.</summary>
    public bool AllLedsBlack => Colors.Count > 0 && Colors.All(c => (c & 0x00FFFFFF) == 0);
}

/// <summary>Little-endian sequential reader over a packet payload.</summary>
internal sealed class OrgbReader(byte[] data)
{
    private readonly byte[] _data = data;
    private int _pos;

    public int Position => _pos;
    public int Remaining => _data.Length - _pos;

    private void Need(int count)
    {
        if (_pos + count > _data.Length)
            throw new OrgbProtocolException(
                $"packet truncated: needed {count} bytes at offset {_pos}, have {_data.Length - _pos}");
    }

    public byte ReadByte()
    {
        Need(1);
        return _data[_pos++];
    }

    public ushort ReadU16()
    {
        Need(2);
        var v = BinaryPrimitives.ReadUInt16LittleEndian(_data.AsSpan(_pos));
        _pos += 2;
        return v;
    }

    public uint ReadU32()
    {
        Need(4);
        var v = BinaryPrimitives.ReadUInt32LittleEndian(_data.AsSpan(_pos));
        _pos += 4;
        return v;
    }

    public int ReadI32()
    {
        Need(4);
        var v = BinaryPrimitives.ReadInt32LittleEndian(_data.AsSpan(_pos));
        _pos += 4;
        return v;
    }

    public void Skip(int count)
    {
        Need(count);
        _pos += count;
    }

    /// <summary>ushort length (including the null terminator) followed by that many bytes.</summary>
    public string ReadString()
    {
        var len = ReadU16();
        if (len == 0) return string.Empty;
        Need(len);
        var span = _data.AsSpan(_pos, len);
        _pos += len;
        // strip the trailing null terminator (and any padding nulls)
        var end = span.Length;
        while (end > 0 && span[end - 1] == 0) end--;
        return Encoding.UTF8.GetString(span[..end]);
    }
}

/// <summary>Little-endian sequential writer.</summary>
internal sealed class OrgbWriter
{
    private readonly MemoryStream _ms = new();

    public int Length => (int)_ms.Length;

    public void WriteU16(ushort v)
    {
        Span<byte> b = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16LittleEndian(b, v);
        _ms.Write(b);
    }

    public void WriteU32(uint v)
    {
        Span<byte> b = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(b, v);
        _ms.Write(b);
    }

    public void WriteI32(int v)
    {
        Span<byte> b = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(b, v);
        _ms.Write(b);
    }

    public void WriteString(string s)
    {
        var bytes = Encoding.UTF8.GetBytes(s ?? string.Empty);
        WriteU16((ushort)(bytes.Length + 1));
        _ms.Write(bytes);
        _ms.WriteByte(0);
    }

    /// <summary>Raw null-terminated string with no length prefix (profile packets).</summary>
    public void WriteCString(string s)
    {
        var bytes = Encoding.UTF8.GetBytes(s ?? string.Empty);
        _ms.Write(bytes);
        _ms.WriteByte(0);
    }

    public byte[] ToArray() => _ms.ToArray();

    /// <summary>
    /// Patch a 4-byte little-endian total size into the first four bytes. Used for the
    /// data_size field that prefixes UPDATELEDS / UPDATEMODE payloads.
    /// </summary>
    public byte[] ToArrayWithSizePrefix()
    {
        var buf = _ms.ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0), (uint)buf.Length);
        return buf;
    }
}

public sealed class OrgbProtocolException(string message) : Exception(message);

internal static class OrgbColor
{
    /// <summary>OpenRGB stores colours as 0x00BBGGRR.</summary>
    public static uint Pack(byte r, byte g, byte b) => (uint)(r | (g << 8) | (b << 16));

    public static byte R(uint c) => (byte)(c & 0xFF);
    public static byte G(uint c) => (byte)((c >> 8) & 0xFF);
    public static byte B(uint c) => (byte)((c >> 16) & 0xFF);

    public const uint Black = 0u;
}
