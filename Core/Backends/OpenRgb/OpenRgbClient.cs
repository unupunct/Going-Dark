using System.Buffers.Binary;
using System.Net.Sockets;
using GoingDark.Core.Diagnostics;

namespace GoingDark.Core.Backends.OpenRgb;

/// <summary>
/// A synchronous OpenRGB SDK client. Deliberately blocking: every call is a short
/// request/response over loopback, and the backend runs the whole conversation on a
/// worker thread. Never throws out of the public surface except <see cref="OrgbProtocolException"/>
/// and socket errors, which the backend catches.
/// </summary>
internal sealed class OpenRgbClient : IDisposable
{
    private const string Src = "OpenRGB";

    private TcpClient? _tcp;
    private NetworkStream? _stream;
    private bool _deviceListDirty;

    public string Host { get; }
    public int Port { get; }

    /// <summary>Version negotiated with the server: min(client, server).</summary>
    public uint ProtocolVersion { get; private set; }

    public uint ServerProtocolVersion { get; private set; }

    public bool IsConnected => _tcp?.Connected == true;

    public OpenRgbClient(string host = "127.0.0.1", int port = OrgbPacket.DefaultPort)
    {
        Host = host;
        Port = port;
    }

    public void Connect(int connectTimeoutMs = 1500, int ioTimeoutMs = 5000)
    {
        var tcp = new TcpClient { NoDelay = true };
        try
        {
            // ConnectAsync with a cancellation token, rather than BeginConnect + WaitOne: abandoning
            // a BeginConnect leaves a faulted Task nobody observes, which surfaces later as an
            // unobserved-exception on the finaliser thread.
            using var cts = new CancellationTokenSource(connectTimeoutMs);
            tcp.ConnectAsync(Host, Port, cts.Token).AsTask().GetAwaiter().GetResult();
        }
        catch (OperationCanceledException)
        {
            tcp.Dispose();
            throw new SocketException((int)SocketError.TimedOut);
        }
        catch
        {
            tcp.Dispose();
            throw;
        }

        _tcp = tcp;
        _stream = tcp.GetStream();
        _stream.ReadTimeout = ioTimeoutMs;
        _stream.WriteTimeout = ioTimeoutMs;

        NegotiateProtocol();
        SetClientName("GOING DARK");
    }

    private void NegotiateProtocol()
    {
        // A pre-1.0 server simply ignores packet 40, so use a short window and fall back to 0.
        var previous = _stream!.ReadTimeout;
        _stream.ReadTimeout = 1200;
        try
        {
            var w = new OrgbWriter();
            w.WriteU32(OrgbPacket.ClientProtocolVersion);
            Send(0, OrgbPacket.RequestProtocolVersion, w.ToArray());

            var payload = Receive(OrgbPacket.RequestProtocolVersion);
            ServerProtocolVersion = new OrgbReader(payload).ReadU32();
            ProtocolVersion = Math.Min(ServerProtocolVersion, OrgbPacket.ClientProtocolVersion);
            DiagLog.Debug(Src, $"protocol negotiated: server v{ServerProtocolVersion}, using v{ProtocolVersion}");
        }
        catch (Exception ex)
        {
            ServerProtocolVersion = 0;
            ProtocolVersion = 0;
            DiagLog.Debug(Src, $"protocol version request unanswered ({ex.GetType().Name}), assuming v0");
        }
        finally
        {
            _stream.ReadTimeout = previous;
        }
    }

    public void SetClientName(string name)
    {
        var w = new OrgbWriter();
        w.WriteCString(name);
        Send(0, OrgbPacket.SetClientName, w.ToArray());
    }

    public int GetControllerCount()
    {
        Send(0, OrgbPacket.RequestControllerCount, []);
        var payload = Receive(OrgbPacket.RequestControllerCount);
        return (int)new OrgbReader(payload).ReadU32();
    }

    public OrgbController GetController(int index)
    {
        byte[] request;
        if (ProtocolVersion >= 1)
        {
            var w = new OrgbWriter();
            w.WriteU32(ProtocolVersion);
            request = w.ToArray();
        }
        else
        {
            request = [];
        }

        Send((uint)index, OrgbPacket.RequestControllerData, request);
        var payload = Receive(OrgbPacket.RequestControllerData);
        var controller = ParseController(payload, ProtocolVersion);
        controller.Index = index;
        return controller;
    }

    public List<OrgbController> GetAllControllers()
    {
        var count = GetControllerCount();
        var list = new List<OrgbController>(count);
        for (var i = 0; i < count; i++)
        {
            try
            {
                list.Add(GetController(i));
            }
            catch (OrgbProtocolException ex)
            {
                DiagLog.Warn(Src, $"controller {i} description could not be parsed: {ex.Message}");
            }
        }
        return list;
    }

    /// <summary>Ask the server to switch a controller into its per-LED ("Direct"/"Custom") mode.</summary>
    public void SetCustomMode(int deviceIndex) =>
        Send((uint)deviceIndex, OrgbPacket.RgbControllerSetCustomMode, []);

    public void UpdateLeds(int deviceIndex, IReadOnlyList<uint> colors)
    {
        var w = new OrgbWriter();
        w.WriteU32(0); // data_size placeholder
        w.WriteU16((ushort)colors.Count);
        foreach (var c in colors) w.WriteU32(c);
        Send((uint)deviceIndex, OrgbPacket.RgbControllerUpdateLeds, w.ToArrayWithSizePrefix());
    }

    public void UpdateZoneLeds(int deviceIndex, int zoneIndex, IReadOnlyList<uint> colors)
    {
        var w = new OrgbWriter();
        w.WriteU32(0); // data_size placeholder
        w.WriteU32((uint)zoneIndex);
        w.WriteU16((ushort)colors.Count);
        foreach (var c in colors) w.WriteU32(c);
        Send((uint)deviceIndex, OrgbPacket.RgbControllerUpdateZoneLeds, w.ToArrayWithSizePrefix());
    }

    public void UpdateMode(int deviceIndex, int modeIndex, OrgbMode mode) =>
        SendModePacket(OrgbPacket.RgbControllerUpdateMode, deviceIndex, modeIndex, mode);

    public void SaveMode(int deviceIndex, int modeIndex, OrgbMode mode) =>
        SendModePacket(OrgbPacket.RgbControllerSaveMode, deviceIndex, modeIndex, mode);

    private void SendModePacket(uint packetId, int deviceIndex, int modeIndex, OrgbMode mode)
    {
        var w = new OrgbWriter();
        w.WriteU32(0); // data_size placeholder
        w.WriteI32(modeIndex);
        WriteMode(w, mode, ProtocolVersion);
        Send((uint)deviceIndex, packetId, w.ToArrayWithSizePrefix());
    }

    // ---------------------------------------------------------------- profiles

    public bool SupportsProfiles => ProtocolVersion >= 2;

    public List<string> GetProfileList()
    {
        if (!SupportsProfiles) return [];
        Send(0, OrgbPacket.ProfileGetList, []);
        var payload = Receive(OrgbPacket.ProfileGetList);
        var r = new OrgbReader(payload);
        r.ReadU32();                       // data_size
        var count = r.ReadU16();
        var names = new List<string>(count);
        for (var i = 0; i < count; i++) names.Add(r.ReadString());
        return names;
    }

    public void SaveProfile(string name)
    {
        var w = new OrgbWriter();
        w.WriteCString(name);
        Send(0, OrgbPacket.ProfileSave, w.ToArray());
    }

    public void LoadProfile(string name)
    {
        var w = new OrgbWriter();
        w.WriteCString(name);
        Send(0, OrgbPacket.ProfileLoad, w.ToArray());
    }

    public void DeleteProfile(string name)
    {
        var w = new OrgbWriter();
        w.WriteCString(name);
        Send(0, OrgbPacket.ProfileDelete, w.ToArray());
    }

    // ---------------------------------------------------------------- transport

    private void Send(uint deviceId, uint packetId, byte[] payload)
    {
        if (_stream is null) throw new InvalidOperationException("OpenRGB client is not connected.");

        var frame = new byte[OrgbPacket.HeaderSize + payload.Length];
        OrgbPacket.Magic.CopyTo(frame, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(4), deviceId);
        BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(8), packetId);
        BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(12), (uint)payload.Length);
        if (payload.Length > 0) payload.CopyTo(frame, OrgbPacket.HeaderSize);

        _stream.Write(frame, 0, frame.Length);
        _stream.Flush();
    }

    /// <summary>
    /// Read packets until the expected id arrives. DEVICE_LIST_UPDATED and any other
    /// unsolicited server packet is consumed and skipped.
    /// </summary>
    private byte[] Receive(uint expectedPacketId)
    {
        if (_stream is null) throw new InvalidOperationException("OpenRGB client is not connected.");

        for (var attempt = 0; attempt < 16; attempt++)
        {
            var header = ReadExactly(OrgbPacket.HeaderSize);
            if (header[0] != (byte)'O' || header[1] != (byte)'R' || header[2] != (byte)'G' || header[3] != (byte)'B')
                throw new OrgbProtocolException("bad packet magic - stream out of sync");

            var packetId = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(8));
            var size = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(12));
            if (size > 32 * 1024 * 1024)
                throw new OrgbProtocolException($"implausible packet size {size}");

            var body = size > 0 ? ReadExactly((int)size) : [];

            if (packetId == expectedPacketId) return body;

            if (packetId == OrgbPacket.DeviceListUpdated)
            {
                _deviceListDirty = true;
                DiagLog.Debug(Src, "server reported device list updated");
                continue;
            }

            DiagLog.Debug(Src, $"ignoring unsolicited packet {packetId} ({size} bytes)");
        }

        throw new OrgbProtocolException($"no response to packet {expectedPacketId} after 16 frames");
    }

    private byte[] ReadExactly(int count)
    {
        var buffer = new byte[count];
        var read = 0;
        while (read < count)
        {
            var n = _stream!.Read(buffer, read, count - read);
            if (n <= 0) throw new OrgbProtocolException("connection closed by OpenRGB server");
            read += n;
        }
        return buffer;
    }

    public bool ConsumeDeviceListDirty()
    {
        var v = _deviceListDirty;
        _deviceListDirty = false;
        return v;
    }

    // ---------------------------------------------------------------- serialisation

    internal static OrgbController ParseController(byte[] payload, uint protocol)
    {
        var r = new OrgbReader(payload);
        r.ReadU32(); // data_size - present but the layout is strictly sequential

        var c = new OrgbController
        {
            Type = (OrgbDeviceType)r.ReadI32(),
            Name = r.ReadString()
        };

        if (protocol >= 1) c.Vendor = r.ReadString();
        c.Description = r.ReadString();
        c.Version = r.ReadString();
        c.Serial = r.ReadString();
        c.Location = r.ReadString();

        var numModes = r.ReadU16();
        c.ActiveMode = r.ReadI32();
        for (var i = 0; i < numModes; i++)
        {
            var m = ReadMode(r, protocol);
            m.Index = i;
            c.Modes.Add(m);
        }

        var numZones = r.ReadU16();
        for (var i = 0; i < numZones; i++)
        {
            var z = new OrgbZone
            {
                Index = i,
                Name = r.ReadString(),
                Type = r.ReadI32(),
                LedsMin = r.ReadU32(),
                LedsMax = r.ReadU32(),
                LedsCount = r.ReadU32()
            };
            var matrixLen = r.ReadU16();
            if (matrixLen > 0)
            {
                z.MatrixHeight = r.ReadU32();
                z.MatrixWidth = r.ReadU32();
                // matrix_len counts the whole matrix block including the two dimensions
                var remaining = matrixLen - 8;
                if (remaining > 0) r.Skip(remaining);
            }
            if (protocol >= 4)
            {
                var numSegments = r.ReadU16();
                for (var s = 0; s < numSegments; s++)
                {
                    r.ReadString();            // segment name
                    r.ReadI32();               // segment type
                    r.ReadU32();               // start index
                    r.ReadU32();               // led count
                }
            }
            if (protocol >= 5) r.ReadU32();    // zone flags
            c.Zones.Add(z);
        }

        var numLeds = r.ReadU16();
        for (var i = 0; i < numLeds; i++)
        {
            c.Leds.Add(new OrgbLed { Name = r.ReadString(), Value = r.ReadU32() });
        }

        var numColors = r.ReadU16();
        for (var i = 0; i < numColors; i++) c.Colors.Add(r.ReadU32());

        return c;
    }

    private static OrgbMode ReadMode(OrgbReader r, uint protocol)
    {
        var m = new OrgbMode
        {
            Name = r.ReadString(),
            Value = r.ReadI32(),
            Flags = (OrgbModeFlags)r.ReadU32(),
            SpeedMin = r.ReadU32(),
            SpeedMax = r.ReadU32()
        };

        if (protocol >= 3)
        {
            m.BrightnessMin = r.ReadU32();
            m.BrightnessMax = r.ReadU32();
        }

        m.ColorsMin = r.ReadU32();
        m.ColorsMax = r.ReadU32();
        m.Speed = r.ReadU32();

        if (protocol >= 3) m.Brightness = r.ReadU32();

        m.Direction = r.ReadU32();
        m.ColorMode = (OrgbColorMode)r.ReadU32();

        var numColors = r.ReadU16();
        for (var i = 0; i < numColors; i++) m.Colors.Add(r.ReadU32());

        return m;
    }

    private static void WriteMode(OrgbWriter w, OrgbMode m, uint protocol)
    {
        w.WriteString(m.Name);
        w.WriteI32(m.Value);
        w.WriteU32((uint)m.Flags);
        w.WriteU32(m.SpeedMin);
        w.WriteU32(m.SpeedMax);

        if (protocol >= 3)
        {
            w.WriteU32(m.BrightnessMin);
            w.WriteU32(m.BrightnessMax);
        }

        w.WriteU32(m.ColorsMin);
        w.WriteU32(m.ColorsMax);
        w.WriteU32(m.Speed);

        if (protocol >= 3) w.WriteU32(m.Brightness);

        w.WriteU32(m.Direction);
        w.WriteU32((uint)m.ColorMode);

        w.WriteU16((ushort)m.Colors.Count);
        foreach (var c in m.Colors) w.WriteU32(c);
    }

    public void Dispose()
    {
        try { _stream?.Dispose(); } catch { /* ignored */ }
        try { _tcp?.Dispose(); } catch { /* ignored */ }
        _stream = null;
        _tcp = null;
    }
}
