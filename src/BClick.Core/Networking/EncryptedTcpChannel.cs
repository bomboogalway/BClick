using System.Buffers.Binary;
using System.Net.Sockets;
using BClick.Core.Protocol;
using BClick.Core.Security;

namespace BClick.Core.Networking;

/// <summary>
/// Thread-safe, length-prefixed, AES-256-GCM encrypted TCP channel for reliable control,
/// mouse clicks, keyboard events, clipboard sync, and chunked file transfers.
/// </summary>
public sealed class EncryptedTcpChannel : IDisposable
{
    private readonly TcpClient _client;
    private readonly NetworkStream _stream;
    private readonly CryptoSession _crypto;
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private bool _disposed;

    public CryptoSession Crypto => _crypto;
    public bool IsConnected => !_disposed && _client.Connected;

    public EncryptedTcpChannel(TcpClient client, CryptoSession crypto)
    {
        _client = client;
        _client.NoDelay = true; // Disable Nagle for low-latency clicks & keys
        _stream = client.GetStream();
        _crypto = crypto;
    }

    public async Task SendAsync(MessageType type, byte[] payload, CancellationToken ct = default)
    {
        if (_disposed) return;

        byte[] plainFrame = PacketCodec.EncodeFrame(type, payload);
        byte[] encrypted = _crypto.EncryptTcp(plainFrame);
        byte[] header = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header, encrypted.Length);

        await _sendLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await _stream.WriteAsync(header, ct).ConfigureAwait(false);
            await _stream.WriteAsync(encrypted, ct).ConfigureAwait(false);
            await _stream.FlushAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    public async Task<PacketFrame?> ReceiveAsync(CancellationToken ct = default)
    {
        byte[] header = new byte[4];
        int headerRead = await ReadExactOrEofAsync(_stream, header, ct).ConfigureAwait(false);
        if (headerRead == 0)
            return null;

        int encryptedLen = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (encryptedLen < CryptoSession.NonceSize + CryptoSession.TagSize + 1 ||
            encryptedLen > PacketCodec.MaxTcpPayloadBytes + CryptoSession.NonceSize + CryptoSession.TagSize + 1)
        {
            throw new InvalidDataException($"Invalid encrypted frame length: {encryptedLen}");
        }

        byte[] encrypted = new byte[encryptedLen];
        int bodyRead = await ReadExactOrEofAsync(_stream, encrypted, ct).ConfigureAwait(false);
        if (bodyRead < encryptedLen)
            return null;

        byte[] plain = _crypto.DecryptTcp(encrypted);
        return PacketCodec.DecodeFrame(plain);
    }

    private static async Task<int> ReadExactOrEofAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        int total = 0;
        while (total < buffer.Length)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(total, buffer.Length - total), ct).ConfigureAwait(false);
            if (read == 0)
                return total;
            total += read;
        }
        return total;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _stream.Dispose(); } catch { }
        try { _client.Dispose(); } catch { }
        _sendLock.Dispose();
        _crypto.Dispose();
    }
}
