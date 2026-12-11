using System.Buffers.Binary;
using System.Text;
using BClick.Core.Models;

namespace BClick.Core.Protocol;

public readonly record struct PacketFrame(MessageType Type, byte[] Payload);

public static class PacketCodec
{
    public const int ProtocolVersion = 1;
    public const int MaxTcpPayloadBytes = 64 * 1024 * 1024;   // 64 MB cap per single TCP frame
    public const int FileChunkSize = 1024 * 1024;             // 1 MB chunks for fast multi-GB transfers
    public const long MaxFileTransferBytes = 5L * 1024 * 1024 * 1024; // 5 GB max file size

    public static byte[] EncodeFrame(MessageType type, byte[] payload)
    {
        var buffer = new byte[1 + payload.Length];
        buffer[0] = (byte)type;
        if (payload.Length > 0)
            Buffer.BlockCopy(payload, 0, buffer, 1, payload.Length);
        return buffer;
    }

    public static PacketFrame DecodeFrame(ReadOnlySpan<byte> data)
    {
        if (data.Length < 1)
            throw new InvalidDataException("Empty packet frame.");
        var type = (MessageType)data[0];
        var payload = data.Length > 1 ? data[1..].ToArray() : Array.Empty<byte>();
        return new PacketFrame(type, payload);
    }

    // --- PeerInfoUpdate ---
    public static byte[] EncodePeerInfo(string machineName, int screenWidth, int screenHeight, int udpPort, int gridX = 0, int gridY = 0)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        bw.Write(machineName);
        bw.Write(screenWidth);
        bw.Write(screenHeight);
        bw.Write(udpPort);
        bw.Write(gridX);
        bw.Write(gridY);
        return ms.ToArray();
    }

    public static (string MachineName, int ScreenWidth, int ScreenHeight, int UdpPort, int GridX, int GridY) DecodePeerInfo(byte[] payload)
    {
        using var ms = new MemoryStream(payload);
        using var br = new BinaryReader(ms, Encoding.UTF8, leaveOpen: true);
        return (br.ReadString(), br.ReadInt32(), br.ReadInt32(), br.ReadInt32(), br.ReadInt32(), br.ReadInt32());
    }

    // --- FocusEnter / FocusLeave ---
    public static byte[] EncodeFocusTransition(ScreenEdge edge, double normalizedPosition)
    {
        var buf = new byte[9];
        buf[0] = (byte)edge;
        BinaryPrimitives.WriteDoubleLittleEndian(buf.AsSpan(1, 8), normalizedPosition);
        return buf;
    }

    public static (ScreenEdge Edge, double NormalizedPosition) DecodeFocusTransition(byte[] payload)
    {
        var edge = (ScreenEdge)payload[0];
        double norm = BinaryPrimitives.ReadDoubleLittleEndian(payload.AsSpan(1, 8));
        return (edge, norm);
    }

    // --- MouseMoveUdp (low-latency relative delta + sequence) ---
    public static byte[] EncodeMouseMoveUdp(uint sequence, int dx, int dy)
    {
        var buf = new byte[12];
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0, 4), sequence);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(4, 4), dx);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(8, 4), dy);
        return buf;
    }

    public static (uint Sequence, int Dx, int Dy) DecodeMouseMoveUdp(ReadOnlySpan<byte> payload)
    {
        uint seq = BinaryPrimitives.ReadUInt32LittleEndian(payload[..4]);
        int dx = BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(4, 4));
        int dy = BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(8, 4));
        return (seq, dx, dy);
    }

    // --- MouseButton ---
    public static byte[] EncodeMouseButton(MouseButtonKind button, bool isDown)
    {
        return new byte[] { (byte)button, isDown ? (byte)1 : (byte)0 };
    }

    public static (MouseButtonKind Button, bool IsDown) DecodeMouseButton(byte[] payload)
    {
        return ((MouseButtonKind)payload[0], payload[1] != 0);
    }

    // --- MouseWheel ---
    public static byte[] EncodeMouseWheel(int delta, bool isHorizontal)
    {
        var buf = new byte[5];
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(0, 4), delta);
        buf[4] = isHorizontal ? (byte)1 : (byte)0;
        return buf;
    }

    public static (int Delta, bool IsHorizontal) DecodeMouseWheel(byte[] payload)
    {
        return (BinaryPrimitives.ReadInt32LittleEndian(payload.AsSpan(0, 4)), payload[4] != 0);
    }

    // --- KeyEvent ---
    public static byte[] EncodeKeyEvent(uint vkCode, uint scanCode, bool isKeyUp, bool isExtended)
    {
        var buf = new byte[10];
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0, 4), vkCode);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(4, 4), scanCode);
        buf[8] = isKeyUp ? (byte)1 : (byte)0;
        buf[9] = isExtended ? (byte)1 : (byte)0;
        return buf;
    }

    public static (uint VkCode, uint ScanCode, bool IsKeyUp, bool IsExtended) DecodeKeyEvent(byte[] payload)
    {
        return (
            BinaryPrimitives.ReadUInt32LittleEndian(payload.AsSpan(0, 4)),
            BinaryPrimitives.ReadUInt32LittleEndian(payload.AsSpan(4, 4)),
            payload[8] != 0,
            payload[9] != 0
        );
    }

    // --- Clipboard ---
    public static byte[] EncodeClipboardText(string text) => Encoding.UTF8.GetBytes(text);
    public static string DecodeClipboardText(byte[] payload) => Encoding.UTF8.GetString(payload);

    // --- File Transfer ---
    public static byte[] EncodeFileOffer(string transferId, string fileName, long fileSize)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        bw.Write(transferId);
        bw.Write(fileName);
        bw.Write(fileSize);
        return ms.ToArray();
    }

    public static (string TransferId, string FileName, long FileSize) DecodeFileOffer(byte[] payload)
    {
        using var ms = new MemoryStream(payload);
        using var br = new BinaryReader(ms, Encoding.UTF8, leaveOpen: true);
        return (br.ReadString(), br.ReadString(), br.ReadInt64());
    }

    public static byte[] EncodeFileChunk(string transferId, long offset, byte[] data, int count)
    {
        using var ms = new MemoryStream(transferId.Length + 16 + count);
        using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        bw.Write(transferId);
        bw.Write(offset);
        bw.Write(count);
        bw.Write(data, 0, count);
        return ms.ToArray();
    }

    public static (string TransferId, long Offset, byte[] Data) DecodeFileChunk(byte[] payload)
    {
        using var ms = new MemoryStream(payload);
        using var br = new BinaryReader(ms, Encoding.UTF8, leaveOpen: true);
        string id = br.ReadString();
        long offset = br.ReadInt64();
        int count = br.ReadInt32();
        byte[] data = br.ReadBytes(count);
        return (id, offset, data);
    }

    public static byte[] EncodeFileTransferId(string transferId) => Encoding.UTF8.GetBytes(transferId);
    public static string DecodeFileTransferId(byte[] payload) => Encoding.UTF8.GetString(payload);

    // --- SystemCommand ---
    public static byte[] EncodeSystemCommand(SystemCommandKind cmd) => new byte[] { (byte)cmd };
    public static SystemCommandKind DecodeSystemCommand(byte[] payload) => (SystemCommandKind)payload[0];

    // --- Heartbeat ---
    public static byte[] EncodeHeartbeat(long timestampTicks)
    {
        var buf = new byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(buf, timestampTicks);
        return buf;
    }

    public static long DecodeHeartbeat(byte[] payload) => BinaryPrimitives.ReadInt64LittleEndian(payload);
}
