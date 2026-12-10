using System.Net;
using System.Net.Sockets;
using BClick.App.Native;
using BClick.Core.Layout;
using BClick.Core.Models;
using BClick.Core.Networking;
using BClick.Core.Protocol;
using BClick.Core.Security;

namespace BClick.App.Services;

/// <summary>
/// Orchestrates Client mode: discovers Hosts on the LAN (or connects via IP/port),
/// performs mutual pairing-code authentication, punches through Windows Firewall with UDP pings,
/// accepts both encrypted UDP and TCP-fallback pointer movement with smooth 1:1 cursor tracking,
/// injects mouse/keyboard via SendInput, and smoothly returns control at screen edges.
/// </summary>
public sealed class BClickClientService : IDisposable
{
    private readonly AppSettings _settings;
    private readonly ClipboardSyncService _clipboard;
    private readonly FileTransferService _fileTransfer;
    private readonly LanDiscoveryService _discovery = new();

    private EncryptedTcpChannel? _tcp;
    private EncryptedUdpChannel? _udp;
    private IPEndPoint? _hostUdpEndPoint;
    private CancellationTokenSource? _cts;

    private readonly object _cursorLock = new();
    private volatile bool _hasFocus;
    private long _focusEnteredTicks;
    private long _lastEdgeNotifyTicks;
    private volatile bool _udpTwoWayVerified;
    private VirtualScreenBounds _bounds;
    private double _cursorX;
    private double _cursorY;

    private string _connectedHostName = string.Empty;
    private IPAddress? _connectedHostIp;
    private bool _disposed;

    public bool IsConnected => _tcp?.IsConnected == true;
    public string ConnectedHostName => _connectedHostName;

    public event Action<string>? StatusChanged;
    public event Action<string>? LogMessage;
    public event Action<IReadOnlyList<DiscoveredHost>>? DiscoveredHostsChanged;
    public event Action<bool>? ConnectionStateChanged;

    public BClickClientService(
        AppSettings settings,
        ClipboardSyncService clipboard,
        FileTransferService fileTransfer)
    {
        _settings = settings;
        _clipboard = clipboard;
        _fileTransfer = fileTransfer;

        _discovery.HostsUpdated += hosts => DiscoveredHostsChanged?.Invoke(hosts);
    }

    public void StartDiscovery()
    {
        if (_settings.AutoDiscoveryEnabled)
        {
            _discovery.StartClientListener(_settings.DiscoveryPort);
        }
    }

    public void StopDiscovery() => _discovery.Stop();

    public async Task ConnectAsync(string hostAddress, int port)
    {
        Disconnect();

        if (string.IsNullOrWhiteSpace(hostAddress))
            throw new ArgumentException("Host IP or hostname is required.");

        _cts = new CancellationTokenSource();
        var ct = _cts.Token;

        StatusChanged?.Invoke($"Connecting to {hostAddress}:{port}...");
        LogMessage?.Invoke($"Connecting to Host {hostAddress}:{port}...");

        TcpClient tcpClient = new();
        try
        {
            using var connectTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            connectTimeout.CancelAfter(TimeSpan.FromSeconds(8));
            await tcpClient.ConnectAsync(hostAddress.Trim(), port, connectTimeout.Token).ConfigureAwait(false);
            tcpClient.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);

            _connectedHostIp = (tcpClient.Client.RemoteEndPoint as IPEndPoint)?.Address;

            var crypto = await CryptoSession.PerformClientHandshakeAsync(tcpClient.GetStream(), _settings.PairingCode, connectTimeout.Token)
                .ConfigureAwait(false);

            _tcp = new EncryptedTcpChannel(tcpClient, crypto);
            _udp = new EncryptedUdpChannel(0);

            _bounds = Win32Native.GetVirtualScreenBounds();
            await _tcp.SendAsync(
                MessageType.PeerInfoUpdate,
                PacketCodec.EncodePeerInfo(_settings.MachineName, _bounds.Width, _bounds.Height, _udp.LocalPort),
                ct).ConfigureAwait(false);

            ConnectionStateChanged?.Invoke(true);
            StatusChanged?.Invoke($"Connected to {hostAddress}:{port} (Encrypted)");
            LogMessage?.Invoke($"Authenticated & connected to Host {hostAddress}:{port} (UDP port {_udp.LocalPort}).");

            _ = Task.Run(() => _udp.RunReceiveLoopAsync(crypto, HandleIncomingMouseDelta, OnUdpPongFromHost, ct), ct);
            _ = Task.Run(() => UdpPingLoopAsync(crypto, ct), ct);
            _ = Task.Run(() => ReceiveLoopAsync(ct), ct);
        }
        catch (Exception ex)
        {
            tcpClient.Dispose();
            Disconnect();
            StatusChanged?.Invoke($"Connection failed: {ex.Message}");
            LogMessage?.Invoke($"Connection failed: {ex.Message}");
            throw;
        }
    }

    public void Disconnect()
    {
        bool wasConnected = IsConnected;
        _hasFocus = false;
        _udpTwoWayVerified = false;
        _connectedHostName = string.Empty;
        _connectedHostIp = null;
        _hostUdpEndPoint = null;

        try { _cts?.Cancel(); } catch { }
        _tcp?.Dispose();
        _tcp = null;
        _udp?.Dispose();
        _udp = null;
        _cts?.Dispose();
        _cts = null;

        if (wasConnected)
        {
            ConnectionStateChanged?.Invoke(false);
            StatusChanged?.Invoke("Disconnected");
            LogMessage?.Invoke("Disconnected from Host.");
        }
    }

    public async Task SendClipboardTextAsync(string text)
    {
        if (!IsConnected || !_settings.ClipboardSyncEnabled || _tcp is null) return;
        try { await _tcp.SendAsync(MessageType.ClipboardText, PacketCodec.EncodeClipboardText(text)).ConfigureAwait(false); }
        catch { }
    }

    public async Task SendClipboardImageAsync(byte[] pngBytes)
    {
        if (!IsConnected || !_settings.ClipboardSyncEnabled || _tcp is null) return;
        try { await _tcp.SendAsync(MessageType.ClipboardImage, pngBytes).ConfigureAwait(false); }
        catch { }
    }

    public async Task SendFilesToHostAsync(IEnumerable<string> filePaths)
    {
        if (!IsConnected || _tcp is null) return;
        string targetName = string.IsNullOrEmpty(_connectedHostName) ? "Host" : _connectedHostName;
        await _fileTransfer.SendFilesAsync(_tcp, targetName, filePaths).ConfigureAwait(false);
    }

    public void HandleLocalSessionLocked()
    {
        if (IsConnected && _settings.SyncedLockEnabled && _tcp is not null)
        {
            _ = _tcp.SendAsync(MessageType.SystemCommand, PacketCodec.EncodeSystemCommand(SystemCommandKind.LockWorkStation));
        }
    }

    /// <summary>
    /// Periodically sends an encrypted UdpPing to the Host's UDP port to punch through Windows Firewall
    /// and confirm low-latency UDP pointer transport.
    /// </summary>
    private async Task UdpPingLoopAsync(CryptoSession crypto, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var ep = _hostUdpEndPoint;
            if (ep is not null && _udp is not null)
            {
                _udp.SendUdpPing(crypto, ep);
            }

            try { await Task.Delay(3000, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
        }
    }

    private void OnUdpPongFromHost()
    {
        if (_udpTwoWayVerified) return;
        _udpTwoWayVerified = true;
        LogMessage?.Invoke("2-way UDP pointer channel verified with Host.");
        if (_tcp is not null)
        {
            _ = _tcp.SendAsync(MessageType.UdpPing, Array.Empty<byte>());
        }
    }

    private void HandleIncomingMouseDelta(int dx, int dy)
    {
        if (!_hasFocus) return;

        ScreenEdge hitEdge = ScreenEdge.None;
        double normalized = 0.5;
        int targetX;
        int targetY;
        VirtualScreenBounds boundsSnapshot;

        lock (_cursorLock)
        {
            if (!_hasFocus) return;

            boundsSnapshot = _bounds;
            int right = boundsSnapshot.Left + boundsSnapshot.Width - 1;
            int bottom = boundsSnapshot.Top + boundsSnapshot.Height - 1;

            _cursorX += dx;
            _cursorY += dy;

            bool graceElapsed = (Environment.TickCount64 - _focusEnteredTicks) >= 150;
            if (graceElapsed)
            {
                if (_cursorX < boundsSnapshot.Left && dx < 0)
                {
                    hitEdge = ScreenEdge.Left;
                    normalized = Math.Clamp((_cursorY - boundsSnapshot.Top) / (double)Math.Max(1, boundsSnapshot.Height - 1), 0.0, 1.0);
                }
                else if (_cursorX > right && dx > 0)
                {
                    hitEdge = ScreenEdge.Right;
                    normalized = Math.Clamp((_cursorY - boundsSnapshot.Top) / (double)Math.Max(1, boundsSnapshot.Height - 1), 0.0, 1.0);
                }
                else if (_cursorY < boundsSnapshot.Top && dy < 0)
                {
                    hitEdge = ScreenEdge.Top;
                    normalized = Math.Clamp((_cursorX - boundsSnapshot.Left) / (double)Math.Max(1, boundsSnapshot.Width - 1), 0.0, 1.0);
                }
                else if (_cursorY > bottom && dy > 0)
                {
                    hitEdge = ScreenEdge.Bottom;
                    normalized = Math.Clamp((_cursorX - boundsSnapshot.Left) / (double)Math.Max(1, boundsSnapshot.Width - 1), 0.0, 1.0);
                }
            }

            _cursorX = Math.Clamp(_cursorX, boundsSnapshot.Left, right);
            _cursorY = Math.Clamp(_cursorY, boundsSnapshot.Top, bottom);
            targetX = (int)Math.Round(_cursorX);
            targetY = (int)Math.Round(_cursorY);
        }

        // Zero-allocation, zero-GetSystemMetrics 1:1 pointer injection
        Win32Native.InjectMouseMoveAbsolute(targetX, targetY, boundsSnapshot);

        // Notify Host of edge hit (throttled), but NEVER drop _hasFocus locally:
        // Only the Host decides if there is a neighboring PC on that edge and sends FocusLeave back!
        if (hitEdge != ScreenEdge.None && _tcp is not null)
        {
            long now = Environment.TickCount64;
            if (now - _lastEdgeNotifyTicks >= 120)
            {
                _lastEdgeNotifyTicks = now;
                _ = _tcp.SendAsync(MessageType.FocusLeave, PacketCodec.EncodeFocusTransition(hitEdge, normalized));
            }
        }
    }

    private async Task ReceiveLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested && _tcp is not null)
            {
                var frame = await _tcp.ReceiveAsync(ct).ConfigureAwait(false);
                if (frame is null) break;
                await HandleHostFrameAsync(frame.Value, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            LogMessage?.Invoke($"Connection lost: {ex.Message}");
        }
        finally
        {
            Disconnect();
        }
    }

    private async Task HandleHostFrameAsync(PacketFrame frame, CancellationToken ct)
    {
        switch (frame.Type)
        {
            case MessageType.PeerInfoUpdate:
                var (hostName, _, _, hostUdpPort, _, _) = PacketCodec.DecodePeerInfo(frame.Payload);
                _connectedHostName = hostName;
                if (hostUdpPort > 0 && _connectedHostIp is not null)
                {
                    _hostUdpEndPoint = new IPEndPoint(_connectedHostIp, hostUdpPort);
                    if (_udp is not null && _tcp is not null)
                        _udp.SendUdpPing(_tcp.Crypto, _hostUdpEndPoint);
                }
                StatusChanged?.Invoke($"Connected to Host '{hostName}' (Encrypted)");
                LogMessage?.Invoke($"Host identified as '{hostName}' (UDP port {hostUdpPort}).");
                break;

            case MessageType.FocusEnter:
                var (entryEdge, normPos) = PacketCodec.DecodeFocusTransition(frame.Payload);
                lock (_cursorLock)
                {
                    _bounds = Win32Native.GetVirtualScreenBounds();
                    var (x, y) = ScreenLayoutManager.ComputeEntryPoint(
                        entryEdge, normPos,
                        _bounds.Left, _bounds.Top, _bounds.Width, _bounds.Height, insetPx: 14);
                    _cursorX = x;
                    _cursorY = y;
                    _focusEnteredTicks = Environment.TickCount64;
                    _hasFocus = true;
                    Win32Native.InjectMouseMoveAbsolute(x, y, _bounds);
                }
                _udp?.ResetSequence();
                StatusChanged?.Invoke($"Controlled by '{_connectedHostName}'");
                break;

            case MessageType.FocusLeave:
                _hasFocus = false;
                StatusChanged?.Invoke($"Connected to Host '{_connectedHostName}' (Idle)");
                break;

            case MessageType.MouseMoveTcp:
                var (_, dx, dy) = PacketCodec.DecodeMouseMoveUdp(frame.Payload);
                HandleIncomingMouseDelta(dx, dy);
                break;

            case MessageType.MouseButton:
                var (btn, isDown) = PacketCodec.DecodeMouseButton(frame.Payload);
                Win32Native.InjectMouseButton(btn, isDown);
                break;

            case MessageType.MouseWheel:
                var (delta, isHoriz) = PacketCodec.DecodeMouseWheel(frame.Payload);
                Win32Native.InjectMouseWheel(delta, isHoriz);
                break;

            case MessageType.KeyEvent:
                var (vk, scan, isUp, isExt) = PacketCodec.DecodeKeyEvent(frame.Payload);
                Win32Native.InjectKeyEvent(vk, scan, isUp, isExt);
                break;

            case MessageType.ClipboardText:
                if (_settings.ClipboardSyncEnabled)
                    _clipboard.ApplyRemoteText(PacketCodec.DecodeClipboardText(frame.Payload));
                break;

            case MessageType.ClipboardImage:
                if (_settings.ClipboardSyncEnabled)
                    _clipboard.ApplyRemoteImage(frame.Payload);
                break;

            case MessageType.FileTransferOffer:
                _fileTransfer.HandleOffer(_connectedHostName == "" ? "Host" : _connectedHostName, frame.Payload);
                break;
            case MessageType.FileTransferChunk:
                _fileTransfer.HandleChunk(frame.Payload);
                break;
            case MessageType.FileTransferComplete:
                _fileTransfer.HandleComplete(frame.Payload);
                break;
            case MessageType.FileTransferCancel:
                _fileTransfer.HandleCancel(frame.Payload);
                break;

            case MessageType.SystemCommand:
                var cmd = PacketCodec.DecodeSystemCommand(frame.Payload);
                if (cmd == SystemCommandKind.LockWorkStation)
                {
                    LogMessage?.Invoke("Locking workstation (synced command from Host).");
                    Win32Native.LockWorkStation();
                }
                else if (cmd == SystemCommandKind.StartScreenSaver)
                {
                    LogMessage?.Invoke("Starting screen saver (synced command from Host).");
                    Win32Native.TriggerScreenSaver();
                }
                break;

            case MessageType.Heartbeat:
                if (_tcp is not null)
                    await _tcp.SendAsync(MessageType.HeartbeatAck, frame.Payload, ct).ConfigureAwait(false);
                break;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Disconnect();
        _discovery.Dispose();
    }
}
