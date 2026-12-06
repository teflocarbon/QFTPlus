using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;

namespace Qpro.GazeBridge;

// Factory tracking from a Teflocast stream. The Teflocast app relays each eye and face reading from the headset on
// 127.0.0.1:47871 to any program that says hello about once a second. Datagrams are little-endian, each starting with a
// four-letter magic and the version (1):
//   TFHI hello   (module → app):  then bits (u32: 1 eyes, 2 face, 0x100 set) and two names (a length byte each; 0 here).
//   TFST state   (app → module, 28 bytes): wanted, available, permitted, running (1 eyes, 2 face), streaming (0 or 1).
//   TFRD reading (app → module, 396 bytes): flags (1 eyes valid, 2 face valid, 4 eye shapes valid), pose id, face source,
//     eyes µs (i64), face µs (i64); each eye: valid, confidence, orientation x y z w, position x y z; the face's two
//     confidences; then XR_FB_face_tracking2's 70 weights in Meta's order.
// Gaze is in head space: right-handed, Y up, each eye looking down its orientation's -Z, as in the other sources' state.
internal sealed class TeflocastState : IDisposable
{
    internal const int Port = 47871;
    internal const long TimeoutMs = 500;
    const uint Version = 1, Eyes = 1, Face = 2;
    const int StateLength = 28, ReadingLength = 396;
    static ReadOnlySpan<byte> Hello => "TFHI"u8;
    static ReadOnlySpan<byte> StateMagic => "TFST"u8;
    static ReadOnlySpan<byte> ReadingMagic => "TFRD"u8;

    readonly IPEndPoint _app;
    readonly byte[] _buffer = new byte[2048], _reading = new byte[ReadingLength], _hello = new byte[14];
    long _readingTick, _helloTick = long.MinValue, _heardTick;

    internal UdpClient Socket { get; }
    /// <summary>What the Teflocast app last said: (available, permitted, running, streaming); null before it answers.</summary>
    internal (uint Available, uint Permitted, uint Running, bool Streaming)? AppState { get; private set; }
    internal bool AppHere(long now) => Packets.Fresh(_heardTick, now, 3000);

    internal TeflocastState(int port = Port)
    {
        _app = new IPEndPoint(IPAddress.Loopback, port);
        Socket = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        Socket.Client.Blocking = false;
        // Without this Windows reports a hello sent while the app is closed as an error on the next receive.
        const int SioUdpConnReset = -1744830452;
        if (OperatingSystem.IsWindows()) Socket.Client.IOControl(SioUdpConnReset, new byte[4], null);
        Hello.CopyTo(_hello);
        BinaryPrimitives.WriteUInt32LittleEndian(_hello.AsSpan(4), Version);
        Claim(false, false);
    }

    /// <summary>Tells the app what VRCFaceTracking gave this module; the app shows it as the listener's.</summary>
    internal void Claim(bool eyes, bool face)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(_hello.AsSpan(8), (eyes ? Eyes : 0) | (face ? Face : 0) | 0x100);
        _hello[12] = _hello[13] = 0;
        _helloTick = long.MinValue;
    }

    /// <summary>Says hello once a second; cheap to call every update.</summary>
    internal void SayHello(long now)
    {
        if (_helloTick != long.MinValue && now - _helloTick < 1000) return;
        _helloTick = now;
        try { Socket.Send(_hello, _hello.Length, _app); }
        catch (SocketException) { }
    }

    internal void Poll(long now)
    {
        try
        {
            for (int i = 0; i < 256 && Socket.Available > 0; i++)
            {
                EndPoint from = new IPEndPoint(IPAddress.Any, 0);
                var packet = _buffer.AsSpan(0, Socket.Client.ReceiveFrom(_buffer, ref from));
                if (from is not IPEndPoint { } sender || !IPAddress.IsLoopback(sender.Address) || packet.Length < 8 ||
                    BinaryPrimitives.ReadUInt32LittleEndian(packet[4..]) != Version) continue;
                if (packet.Length == StateLength && packet.StartsWith(StateMagic))
                {
                    var fields = packet[12..28];
                    AppState = (BinaryPrimitives.ReadUInt32LittleEndian(fields), BinaryPrimitives.ReadUInt32LittleEndian(fields[4..]),
                        BinaryPrimitives.ReadUInt32LittleEndian(fields[8..]), BinaryPrimitives.ReadUInt32LittleEndian(fields[12..]) != 0);
                    _heardTick = now;
                }
                else if (packet.Length == ReadingLength && packet.StartsWith(ReadingMagic))
                {
                    packet.CopyTo(_reading);
                    _readingTick = _heardTick = now;
                }
            }
        }
        catch (SocketException error) when (error.SocketErrorCode is SocketError.WouldBlock or SocketError.IOPending or SocketError.ConnectionReset) { }
    }

    /// <summary>The newest reading in the bridge's 360-byte factory layout, if one came within <see cref="TimeoutMs"/>.</summary>
    internal bool CopyTo(byte[] state, long now)
    {
        if (!Packets.Fresh(_readingTick, now, TimeoutMs)) return false;
        return Convert(_reading, state);
    }

    internal static bool Convert(ReadOnlySpan<byte> reading, byte[] state)
    {
        Array.Clear(state);
        uint flags = BinaryPrimitives.ReadUInt32LittleEndian(reading[8..]);
        bool face = (flags & 2) != 0, eyeShapes = (flags & 4) != 0;
        if (face)
        {
            state[0] = 1;
            for (int i = 0; i < 70; i++)
            {
                float weight = BinaryPrimitives.ReadSingleLittleEndian(reading[(116 + i * 4)..]);
                BinaryPrimitives.WriteSingleLittleEndian(state.AsSpan(4 + i * 4), float.IsFinite(weight) ? Math.Clamp(weight, 0, 1) : 0);
            }
            reading.Slice(108, 8).CopyTo(state.AsSpan(284));
        }
        state[1] = (byte)(face && eyeShapes ? 1 : 0);
        bool any = face;
        for (int side = 0; side < 2; side++)
        {
            var eye = reading.Slice(36 + side * 36, 36);
            bool valid = (flags & 1) != 0 && BinaryPrimitives.ReadUInt32LittleEndian(eye) != 0;
            for (int i = 4; valid && i < 36; i += 4) valid = float.IsFinite(BinaryPrimitives.ReadSingleLittleEndian(eye[i..]));
            if (!valid) continue;
            any = true;
            state[292 + side] = 1;
            eye.Slice(8, 28).CopyTo(state.AsSpan(296 + side * 28));
            eye.Slice(4, 4).CopyTo(state.AsSpan(352 + side * 4));
        }
        return any;
    }

    public void Dispose() => Socket.Dispose();
}
