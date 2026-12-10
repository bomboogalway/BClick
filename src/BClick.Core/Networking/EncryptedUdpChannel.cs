using System.Net;
using System.Net.Sockets;
using BClick.Core.Protocol;
using BClick.Core.Security;

namespace BClick.Core.Networking;

/// <summary>
/// Low-latency AES-256-GCM encrypted UDP channel dedicated to high-frequency mouse pointer movement
/// and firewall-punching UdpPing keepalives. Drops out-of-order / stale sequence numbers.
/// </summary>
public sealed class EncryptedUdpChannel : IDisposable
{
    private readonly UdpClient _udp;
    private uint _txSequence;
    private uint _lastRxSequence;
    private bool _hasRxSequence;
    private bool _disposed;

    public int LocalPort => ((IPEndPoint)_udp.Client.LocalEndPoint!).Port;

    public EncryptedUdpChannel(int bindPort = 0)
    {
        _udp = new UdpClient(new IPEndPoint(IPAddress.Any, bindPort));
        try
        {
            const int SIO_UDP_CONNRESET = -1744830452;
            _udp.Client.IOControl(SIO_UDP_CONNRESET, new byte[] { 0 }, null);
        }
        catch { }
    }

    public void SendMouseMove(CryptoSession crypto, IPEndPoint remoteEndPoint, int dx, int dy)
    {
        if (_disposed) return;
        uint seq = Interlocked.Increment(ref _txSequence);
        byte[] payload = PacketCodec.EncodeMouseMoveUdp(seq, dx, dy);
        byte[] frame = PacketCodec.EncodeFrame(MessageType.MouseMoveUdp, payload);
        byte[] encrypted = crypto.EncryptUdp(frame);
        try
        {
            _udp.Send(encrypted, encrypted.Length, remoteEndPoint);
        }
        catch { }
    }

    public void SendUdpPing(CryptoSession crypto, IPEndPoint remoteEndPoint)
    {
        if (_disposed) return;
        byte[] frame = PacketCodec.EncodeFrame(MessageType.UdpPing, Array.Empty<byte>());
        byte[] encrypted = crypto.EncryptUdp(frame);
        try
        {
            _udp.Send(encrypted, encrypted.Length, remoteEndPoint);
        }
        catch { }
    }

    /// <summary>
    /// Host-side UDP receive loop: listens for encrypted UdpPing packets from connected clients
    /// so we confirm UDP reachability through Windows Firewall and learn the exact remote endpoint.
    /// </summary>
    public async Task RunHostPingListenerAsync(
        Func<IPEndPoint, byte[], bool> tryVerifyPing,
        CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && !_disposed)
        {
            try
            {
                var result = await _udp.ReceiveAsync(ct).ConfigureAwait(false);
                tryVerifyPing(result.RemoteEndPoint, result.Buffer);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch { }
        }
    }

    /// <summary>
    /// Client-side UDP receive loop for encrypted pointer movement deltas and 2-way UdpPing replies.
    /// </summary>
    public async Task RunReceiveLoopAsync(
        CryptoSession crypto,
        Action<int, int> onMouseMove,
        Action? onUdpPongReceived,
        CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && !_disposed)
        {
            try
            {
                var result = await _udp.ReceiveAsync(ct).ConfigureAwait(false);
                byte[] plain = crypto.DecryptUdp(result.Buffer);
                var frame = PacketCodec.DecodeFrame(plain);

                if (frame.Type == MessageType.UdpPing)
                {
                    onUdpPongReceived?.Invoke();
                    continue;
                }

                if (frame.Type != MessageType.MouseMoveUdp)
                    continue;

                var (seq, dx, dy) = PacketCodec.DecodeMouseMoveUdp(frame.Payload);

                if (_hasRxSequence && (int)(seq - _lastRxSequence) <= 0)
                    continue;

                _lastRxSequence = seq;
                _hasRxSequence = true;
                onMouseMove(dx, dy);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch { }
        }
    }

    public void ResetSequence()
    {
        _hasRxSequence = false;
        _lastRxSequence = 0;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _udp.Dispose(); } catch { }
    }
}
