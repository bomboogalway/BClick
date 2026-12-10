using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Threading.Channels;
using BClick.App.Native;
using BClick.Core.Layout;
using BClick.Core.Models;
using BClick.Core.Networking;
using BClick.Core.Protocol;
using BClick.Core.Security;

namespace BClick.App.Services;

/// <summary>
/// Orchestrates Host mode with ultra-low-latency non-blocking Win32 hooks,
/// coalesced UDP/TCP hybrid pointer streaming (auto-fallback if firewall blocks UDP),
/// async cursor parking, clipboard sync, drag-and-drop file transfer, and synced lock.
/// </summary>
public sealed class BClickHostService : IDisposable
{
    private sealed class ClientSession : IDisposable
    {
        public required PeerInfo Info { get; init; }
        public required EncryptedTcpChannel Tcp { get; init; }
        public IPEndPoint? UdpEndPoint { get; set; }
        public volatile bool UdpConfirmed;
        public void Dispose() => Tcp.Dispose();
    }

    private readonly record struct OutboundInputItem(string PeerId, MessageType Type, byte[] Payload);

    private readonly AppSettings _settings;
    private readonly ClipboardSyncService _clipboard;
    private readonly FileTransferService _fileTransfer;
    private readonly LanDiscoveryService _discovery = new();
    private readonly ConcurrentDictionary<string, ClientSession> _clients = new();

    private TcpListener? _listener;
    private EncryptedUdpChannel? _udpChannel;
    private CancellationTokenSource? _cts;

    // Lock-free input pipeline so WH_MOUSE_LL / WH_KEYBOARD_LL never block
    private Channel<OutboundInputItem>? _inputQueue;
    private readonly AutoResetEvent _moveSignal = new(false);
    private int _pendingDx;
    private int _pendingDy;

    private IntPtr _mouseHookId = IntPtr.Zero;
    private IntPtr _keyboardHookId = IntPtr.Zero;
    private Win32Native.LowLevelHookProc? _mouseProc;
    private Win32Native.LowLevelHookProc? _keyboardProc;

    private volatile string _activePeerId = "HOST";
    private VirtualScreenBounds _cachedHostBounds;
    private int _parkX;
    private int _parkY;
    private volatile bool _awaitingPark;
    private long _parkRequestedTicks;
    private long _lastEdgeSwitchTicks;
    private volatile bool _isPaused;
    private volatile bool _isRunning;
    private bool _disposed;

    public ScreenLayoutManager Layout { get; }
    public bool IsRunning => _isRunning;
    public bool IsPaused
    {
        get => _isPaused;
        set
        {
            _isPaused = value;
            if (_isPaused && _activePeerId != "HOST")
                ReturnFocusToHost();
            StatusChanged?.Invoke(BuildStatusText());
        }
    }

    public string ActivePeerId => _activePeerId;

    public event Action<string>? StatusChanged;
    public event Action<string>? LogMessage;
    public event Action<IReadOnlyList<PeerInfo>>? PeersChanged;
    public event Action<string>? ActivePeerChanged;
    public event Action<ScreenEdge, PeerInfo>? EdgeDragDetected;
    public event Action? EdgeDragCleared;

    public BClickHostService(
        AppSettings settings,
        ClipboardSyncService clipboard,
        FileTransferService fileTransfer)
    {
        _settings = settings;
        _clipboard = clipboard;
        _fileTransfer = fileTransfer;

        _cachedHostBounds = Win32Native.GetVirtualScreenBounds();
        Layout = new ScreenLayoutManager(settings.MachineName, _cachedHostBounds.Width, _cachedHostBounds.Height);
    }

    public void Start()
    {
        if (_isRunning) return;

        _cts = new CancellationTokenSource();
        var ct = _cts.Token;

        _cachedHostBounds = Win32Native.GetVirtualScreenBounds();
        Layout.UpdateHostScreen(_cachedHostBounds.Width, _cachedHostBounds.Height);
        _parkX = _cachedHostBounds.Left + _cachedHostBounds.Width / 2;
        _parkY = _cachedHostBounds.Top + _cachedHostBounds.Height / 2;

        _inputQueue = Channel.CreateUnbounded<OutboundInputItem>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false
        });
        Interlocked.Exchange(ref _pendingDx, 0);
        Interlocked.Exchange(ref _pendingDy, 0);

        _udpChannel = new EncryptedUdpChannel(0);
        _listener = new TcpListener(IPAddress.Any, _settings.TcpPort);
        _listener.Start();

        InstallHooks();

        if (_settings.AutoDiscoveryEnabled)
        {
            _discovery.StartHostBeacon(_settings.MachineName, _settings.TcpPort, _settings.DiscoveryPort);
        }

        _isRunning = true;
        _activePeerId = "HOST";
        _awaitingPark = false;
        StatusChanged?.Invoke(BuildStatusText());
        LogMessage?.Invoke($"Host started on TCP port {_settings.TcpPort} / UDP port {_udpChannel.LocalPort} (AES-256-GCM encrypted).");
        PeersChanged?.Invoke(Layout.GetAllPeers());

        _ = Task.Run(() => AcceptLoopAsync(ct), ct);
        _ = Task.Run(() => HeartbeatLoopAsync(ct), ct);
        _ = Task.Run(() => InputDispatchLoopAsync(ct), ct);
        var pointerThread = new Thread(() => PointerFlushLoop(ct))
        {
            IsBackground = true,
            Priority = ThreadPriority.AboveNormal,
            Name = "BClick-PointerFlush"
        };
        pointerThread.Start();
        _ = Task.Run(() => _udpChannel.RunHostPingListenerAsync(HandleUdpPing, ct), ct);
    }

    public void Stop()
    {
        if (!_isRunning) return;
        _isRunning = false;

        ReturnFocusToHost();
        UninstallHooks();
        _discovery.Stop();

        try { _cts?.Cancel(); } catch { }
        try { _moveSignal.Set(); } catch { }
        try { _inputQueue?.Writer.TryComplete(); } catch { }
        try { _listener?.Stop(); } catch { }
        _listener = null;

        foreach (var kv in _clients)
        {
            kv.Value.Dispose();
            Layout.RemoveClient(kv.Key);
        }
        _clients.Clear();

        _udpChannel?.Dispose();
        _udpChannel = null;

        _cts?.Dispose();
        _cts = null;

        PeersChanged?.Invoke(Layout.GetAllPeers());
        StatusChanged?.Invoke("Stopped");
        LogMessage?.Invoke("Host stopped.");
    }

    public void ReturnFocusToHost()
    {
        if (_activePeerId == "HOST") return;

        string previousId = _activePeerId;
        _activePeerId = "HOST";
        _awaitingPark = false;
        Interlocked.Exchange(ref _pendingDx, 0);
        Interlocked.Exchange(ref _pendingDy, 0);
        UpdateFocusFlags("HOST");

        EnqueueInput(previousId, MessageType.FocusLeave, PacketCodec.EncodeFocusTransition(ScreenEdge.None, 0.5));
        ReleaseRemoteModifiers(previousId);

        _cachedHostBounds = Win32Native.GetVirtualScreenBounds();
        int cx = _cachedHostBounds.Left + _cachedHostBounds.Width / 2;
        int cy = _cachedHostBounds.Top + _cachedHostBounds.Height / 2;
        System.Windows.Application.Current?.Dispatcher.BeginInvoke(() => Win32Native.SetCursorPos(cx, cy));

        ActivePeerChanged?.Invoke("HOST");
        StatusChanged?.Invoke(BuildStatusText());
        LogMessage?.Invoke("Focus returned to Host.");
    }

    public void SwitchFocusToPeer(string peerId, ScreenEdge entryEdge = ScreenEdge.None, double normalizedPos = 0.5)
    {
        if (peerId == "HOST")
        {
            ReturnFocusToHost();
            return;
        }

        if (!_clients.TryGetValue(peerId, out var target))
            return;

        if (_activePeerId == peerId)
            return;

        string prevId = _activePeerId;
        if (prevId != "HOST")
        {
            EnqueueInput(prevId, MessageType.FocusLeave, PacketCodec.EncodeFocusTransition(ScreenEdge.None, 0.5));
        }

        _cachedHostBounds = Win32Native.GetVirtualScreenBounds();
        _parkX = _cachedHostBounds.Left + _cachedHostBounds.Width / 2;
        _parkY = _cachedHostBounds.Top + _cachedHostBounds.Height / 2;

        // Clear any stale movement deltas and park the Host cursor asynchronously (outside WH_MOUSE_LL)
        Interlocked.Exchange(ref _pendingDx, 0);
        Interlocked.Exchange(ref _pendingDy, 0);
        _awaitingPark = true;
        _parkRequestedTicks = Environment.TickCount64;
        _lastEdgeSwitchTicks = Environment.TickCount64;
        _activePeerId = peerId;
        UpdateFocusFlags(peerId);

        int px = _parkX;
        int py = _parkY;
        System.Windows.Application.Current?.Dispatcher.BeginInvoke(() => Win32Native.SetCursorPos(px, py));

        EnqueueInput(peerId, MessageType.FocusEnter, PacketCodec.EncodeFocusTransition(entryEdge, normalizedPos));

        ActivePeerChanged?.Invoke(peerId);
        StatusChanged?.Invoke(BuildStatusText());
        LogMessage?.Invoke($"Focus switched to {target.Info.MachineName} ({(target.UdpConfirmed ? "UDP" : "TCP")} pointer).");
    }

    public void MovePeerInLayout(string peerId, int gridX, int gridY)
    {
        if (Layout.MoveClientToCell(peerId, gridX, gridY))
        {
            SavePeerPlacements();
            PeersChanged?.Invoke(Layout.GetAllPeers());
            if (_clients.TryGetValue(peerId, out var session))
            {
                LogMessage?.Invoke($"Moved {session.Info.MachineName} to {session.Info.PositionLabel}.");
            }
        }
    }

    public void SetPeerHotkey(string peerId, HotkeyBinding? hotkey)
    {
        var peer = Layout.GetPeer(peerId);
        if (peer is null || peer.IsHost) return;
        peer.SwitchHotkey = hotkey;
        SavePeerPlacements();
        PeersChanged?.Invoke(Layout.GetAllPeers());
    }

    public async Task BroadcastClipboardTextAsync(string text)
    {
        if (!_isRunning || !_settings.ClipboardSyncEnabled) return;
        byte[] payload = PacketCodec.EncodeClipboardText(text);
        foreach (var client in _clients.Values)
        {
            try { await client.Tcp.SendAsync(MessageType.ClipboardText, payload).ConfigureAwait(false); }
            catch { }
        }
    }

    public async Task BroadcastClipboardImageAsync(byte[] pngBytes)
    {
        if (!_isRunning || !_settings.ClipboardSyncEnabled) return;
        foreach (var client in _clients.Values)
        {
            try { await client.Tcp.SendAsync(MessageType.ClipboardImage, pngBytes).ConfigureAwait(false); }
            catch { }
        }
    }

    public async Task SendFilesToPeerAsync(string peerId, IEnumerable<string> filePaths)
    {
        if (!_clients.TryGetValue(peerId, out var session)) return;
        await _fileTransfer.SendFilesAsync(session.Tcp, session.Info.MachineName, filePaths).ConfigureAwait(false);
    }

    public async Task BroadcastSystemCommandAsync(SystemCommandKind cmd, bool executeLocally = true)
    {
        byte[] payload = PacketCodec.EncodeSystemCommand(cmd);
        foreach (var client in _clients.Values)
        {
            try { await client.Tcp.SendAsync(MessageType.SystemCommand, payload).ConfigureAwait(false); }
            catch { }
        }

        LogMessage?.Invoke($"Sent {cmd} to {_clients.Count} connected client(s).");

        if (executeLocally)
        {
            if (cmd == SystemCommandKind.LockWorkStation)
                Win32Native.LockWorkStation();
            else if (cmd == SystemCommandKind.StartScreenSaver)
                Win32Native.TriggerScreenSaver();
        }
    }

    public void HandleLocalSessionLocked()
    {
        if (_isRunning && _settings.SyncedLockEnabled && _clients.Count > 0)
        {
            _ = BroadcastSystemCommandAsync(SystemCommandKind.LockWorkStation, executeLocally: false);
        }
    }

    /// <summary>
    /// Safely re-installs low-level input hooks on the UI thread after a Secure Desktop / UAC
    /// or lock-screen transition so input capture never stalls.
    /// </summary>
    public void RefreshHooks()
    {
        if (!_isRunning) return;
        System.Windows.Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            if (!_isRunning) return;
            UninstallHooks();
            InstallHooks();
            _cachedHostBounds = Win32Native.GetVirtualScreenBounds();
        });
    }

    // ---------------- Background Input & Pointer Loops ----------------

    private void ReleaseRemoteModifiers(string peerId)
    {
        // Prevent stuck Ctrl/Alt/Shift/Win keys on Client after switching away or after Windows popups
        uint[] modVks = { 0xA2, 0xA3, 0xA4, 0xA5, 0xA0, 0xA1, 0x5B, 0x5C };
        foreach (uint vk in modVks)
        {
            EnqueueInput(peerId, MessageType.KeyEvent, PacketCodec.EncodeKeyEvent(vk, 0, isKeyUp: true, isExtended: false));
        }
    }

    private void EnqueueInput(string peerId, MessageType type, byte[] payload)
    {
        _inputQueue?.Writer.TryWrite(new OutboundInputItem(peerId, type, payload));
    }

    private async Task InputDispatchLoopAsync(CancellationToken ct)
    {
        if (_inputQueue is null) return;

        try
        {
            await foreach (var item in _inputQueue.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                if (_clients.TryGetValue(item.PeerId, out var session) && session.Tcp.IsConnected)
                {
                    try
                    {
                        await session.Tcp.SendAsync(item.Type, item.Payload, ct).ConfigureAwait(false);
                    }
                    catch { }
                }
            }
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>
    /// Dedicated above-normal priority thread that transmits accumulated mouse deltas with
    /// zero artificial sleep delay over verified UDP (or coalesced TCP NoDelay fallback).
    /// </summary>
    private void PointerFlushLoop(CancellationToken ct)
    {
        uint tcpMoveSeq = 0;

        while (!ct.IsCancellationRequested)
        {
            _moveSignal.WaitOne(100);
            if (ct.IsCancellationRequested) break;

            int dx = Interlocked.Exchange(ref _pendingDx, 0);
            int dy = Interlocked.Exchange(ref _pendingDy, 0);
            if (dx == 0 && dy == 0) continue;

            string targetId = _activePeerId;
            if (targetId == "HOST") continue;

            if (_clients.TryGetValue(targetId, out var session) && session.Tcp.IsConnected)
            {
                if (session.UdpConfirmed && _udpChannel is not null && session.UdpEndPoint is not null)
                {
                    _udpChannel.SendMouseMove(session.Tcp.Crypto, session.UdpEndPoint, dx, dy);
                }
                else
                {
                    uint seq = ++tcpMoveSeq;
                    EnqueueInput(targetId, MessageType.MouseMoveTcp, PacketCodec.EncodeMouseMoveUdp(seq, dx, dy));
                }
            }
        }
    }

    private bool HandleUdpPing(IPEndPoint remoteEndPoint, byte[] encryptedPacket)
    {
        foreach (var session in _clients.Values)
        {
            try
            {
                byte[] plain = session.Tcp.Crypto.DecryptUdp(encryptedPacket);
                var frame = PacketCodec.DecodeFrame(plain);
                if (frame.Type == MessageType.UdpPing)
                {
                    session.UdpEndPoint = remoteEndPoint;
                    // Reply back over UDP so the Client can confirm 2-way UDP works through its firewall!
                    _udpChannel?.SendUdpPing(session.Tcp.Crypto, remoteEndPoint);
                    return true;
                }
            }
            catch { }
        }
        return false;
    }

    // ---------------- TCP Accept & Client Session Loop ----------------

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _listener is not null)
        {
            TcpClient? tcpClient = null;
            try
            {
                tcpClient = await _listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                tcpClient.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
                _ = Task.Run(() => HandleClientConnectionAsync(tcpClient, ct), ct);
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (Exception ex)
            {
                tcpClient?.Dispose();
                LogMessage?.Invoke($"Accept error: {ex.Message}");
            }
        }
    }

    private async Task HandleClientConnectionAsync(TcpClient tcpClient, CancellationToken ct)
    {
        string remoteIp = (tcpClient.Client.RemoteEndPoint as IPEndPoint)?.Address.ToString() ?? "unknown";
        ClientSession? session = null;

        try
        {
            LogMessage?.Invoke($"Incoming connection from {remoteIp}...");
            var crypto = await CryptoSession.PerformHostHandshakeAsync(tcpClient.GetStream(), _settings.PairingCode, ct)
                .ConfigureAwait(false);

            var channel = new EncryptedTcpChannel(tcpClient, crypto);

            var hostBounds = Win32Native.GetVirtualScreenBounds();
            await channel.SendAsync(
                MessageType.PeerInfoUpdate,
                PacketCodec.EncodePeerInfo(_settings.MachineName, hostBounds.Width, hostBounds.Height, _udpChannel?.LocalPort ?? 0, 0, 0),
                ct).ConfigureAwait(false);

            var firstFrame = await channel.ReceiveAsync(ct).ConfigureAwait(false);
            if (firstFrame is null || firstFrame.Value.Type != MessageType.PeerInfoUpdate)
                throw new InvalidDataException("Client did not send PeerInfoUpdate.");

            var (machineName, width, height, udpPort, _, _) = PacketCodec.DecodePeerInfo(firstFrame.Value.Payload);

            var saved = _settings.SavedPeers.FirstOrDefault(p =>
                string.Equals(p.MachineName, machineName, StringComparison.OrdinalIgnoreCase));

            var peerInfo = new PeerInfo
            {
                PeerId = Guid.NewGuid().ToString("N"),
                MachineName = string.IsNullOrWhiteSpace(machineName) ? remoteIp : machineName,
                IpAddress = remoteIp,
                UdpPort = udpPort,
                ScreenWidth = Math.Max(1, width),
                ScreenHeight = Math.Max(1, height),
                IsConnected = true,
                SwitchHotkey = saved?.SwitchHotkey?.Clone()
            };

            Layout.AddOrUpdateClient(peerInfo, saved?.GridX, saved?.GridY);
            SavePeerPlacements();

            session = new ClientSession
            {
                Info = peerInfo,
                Tcp = channel,
                UdpEndPoint = udpPort > 0 && IPAddress.TryParse(remoteIp, out var ipAddr)
                    ? new IPEndPoint(ipAddr, udpPort)
                    : null,
                UdpConfirmed = false
            };

            _clients[peerInfo.PeerId] = session;
            PeersChanged?.Invoke(Layout.GetAllPeers());
            StatusChanged?.Invoke(BuildStatusText());
            LogMessage?.Invoke($"Authenticated client '{peerInfo.MachineName}' ({remoteIp}) at {peerInfo.PositionLabel}.");

            while (!ct.IsCancellationRequested)
            {
                var frame = await channel.ReceiveAsync(ct).ConfigureAwait(false);
                if (frame is null) break;
                HandleClientFrame(session, frame.Value, ct);
            }
        }
        catch (UnauthorizedAccessException)
        {
            LogMessage?.Invoke($"Rejected {remoteIp}: invalid pairing code.");
            tcpClient.Dispose();
        }
        catch (OperationCanceledException)
        {
            tcpClient.Dispose();
        }
        catch (Exception ex)
        {
            LogMessage?.Invoke($"Client {session?.Info.MachineName ?? remoteIp} disconnected: {ex.Message}");
            tcpClient.Dispose();
        }
        finally
        {
            if (session is not null)
            {
                _clients.TryRemove(session.Info.PeerId, out _);
                Layout.RemoveClient(session.Info.PeerId);
                session.Dispose();

                if (_activePeerId == session.Info.PeerId)
                {
                    System.Windows.Application.Current?.Dispatcher.BeginInvoke(ReturnFocusToHost);
                }

                PeersChanged?.Invoke(Layout.GetAllPeers());
                StatusChanged?.Invoke(BuildStatusText());
                LogMessage?.Invoke($"Client '{session.Info.MachineName}' removed.");
            }
        }
    }

    private void HandleClientFrame(ClientSession session, PacketFrame frame, CancellationToken ct)
    {
        switch (frame.Type)
        {
            case MessageType.PeerInfoUpdate:
                var (_, w, h, udpPort, _, _) = PacketCodec.DecodePeerInfo(frame.Payload);
                session.Info.ScreenWidth = Math.Max(1, w);
                session.Info.ScreenHeight = Math.Max(1, h);
                session.Info.UdpPort = udpPort;
                if (udpPort > 0 && IPAddress.TryParse(session.Info.IpAddress, out var ip))
                    session.UdpEndPoint = new IPEndPoint(ip, udpPort);
                PeersChanged?.Invoke(Layout.GetAllPeers());
                break;

            case MessageType.FocusLeave:
                if (_activePeerId == session.Info.PeerId)
                {
                    var (hitEdge, normalizedPos) = PacketCodec.DecodeFocusTransition(frame.Payload);
                    var neighbor = Layout.GetNeighbor(session.Info.PeerId, hitEdge);
                    if (neighbor is not null)
                    {
                        var entryEdge = ScreenLayoutManager.OppositeEdge(hitEdge);
                        System.Windows.Application.Current?.Dispatcher.BeginInvoke(() =>
                        {
                            if (neighbor.IsHost)
                                ReturnFocusToHostAtEdge(entryEdge, normalizedPos);
                            else
                                SwitchFocusToPeer(neighbor.PeerId, entryEdge, normalizedPos);
                        });
                    }
                }
                break;

            case MessageType.ClipboardText:
                if (_settings.ClipboardSyncEnabled)
                {
                    string text = PacketCodec.DecodeClipboardText(frame.Payload);
                    _clipboard.ApplyRemoteText(text);
                    foreach (var other in _clients.Values.Where(c => c.Info.PeerId != session.Info.PeerId))
                        _ = other.Tcp.SendAsync(MessageType.ClipboardText, frame.Payload, ct);
                }
                break;

            case MessageType.ClipboardImage:
                if (_settings.ClipboardSyncEnabled)
                {
                    _clipboard.ApplyRemoteImage(frame.Payload);
                    foreach (var other in _clients.Values.Where(c => c.Info.PeerId != session.Info.PeerId))
                        _ = other.Tcp.SendAsync(MessageType.ClipboardImage, frame.Payload, ct);
                }
                break;

            case MessageType.FileTransferOffer:
                _fileTransfer.HandleOffer(session.Info.MachineName, frame.Payload);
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
                if (_settings.SyncedLockEnabled)
                {
                    var cmd = PacketCodec.DecodeSystemCommand(frame.Payload);
                    if (cmd == SystemCommandKind.LockWorkStation)
                        Win32Native.LockWorkStation();
                    else if (cmd == SystemCommandKind.StartScreenSaver)
                        Win32Native.TriggerScreenSaver();
                }
                break;

            case MessageType.UdpPing:
                // Client confirmed over TCP that it received our UDP reply -> 2-way UDP is verified!
                if (!session.UdpConfirmed)
                {
                    session.UdpConfirmed = true;
                    LogMessage?.Invoke($"2-way UDP pointer channel verified for '{session.Info.MachineName}'.");
                }
                break;

            case MessageType.HeartbeatAck:
                long sentTicks = PacketCodec.DecodeHeartbeat(frame.Payload);
                int rttMs = (int)Math.Max(0, (DateTime.UtcNow.Ticks - sentTicks) / TimeSpan.TicksPerMillisecond);
                session.Info.LatencyMs = rttMs;
                break;
        }
    }

    private void ReturnFocusToHostAtEdge(ScreenEdge entryEdge, double normalizedPos)
    {
        if (_activePeerId == "HOST") return;

        string previousId = _activePeerId;
        _activePeerId = "HOST";
        _awaitingPark = false;
        _lastEdgeSwitchTicks = Environment.TickCount64;
        Interlocked.Exchange(ref _pendingDx, 0);
        Interlocked.Exchange(ref _pendingDy, 0);
        UpdateFocusFlags("HOST");

        // Explicitly notify the leaving Client so it cleanly releases focus
        EnqueueInput(previousId, MessageType.FocusLeave, PacketCodec.EncodeFocusTransition(ScreenEdge.None, 0.5));
        ReleaseRemoteModifiers(previousId);

        _cachedHostBounds = Win32Native.GetVirtualScreenBounds();
        var (x, y) = ScreenLayoutManager.ComputeEntryPoint(
            entryEdge, normalizedPos,
            _cachedHostBounds.Left, _cachedHostBounds.Top,
            _cachedHostBounds.Width, _cachedHostBounds.Height, insetPx: 14);
        Win32Native.SetCursorPos(x, y);

        ActivePeerChanged?.Invoke("HOST");
        StatusChanged?.Invoke(BuildStatusText());
        LogMessage?.Invoke($"Focus returned to Host ({entryEdge} edge).");
    }

    private async Task HeartbeatLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(3000, ct).ConfigureAwait(false);
                long nowTicks = DateTime.UtcNow.Ticks;
                byte[] payload = PacketCodec.EncodeHeartbeat(nowTicks);
                foreach (var session in _clients.Values)
                {
                    try { await session.Tcp.SendAsync(MessageType.Heartbeat, payload, ct).ConfigureAwait(false); }
                    catch { }
                }
            }
            catch (OperationCanceledException) { break; }
            catch { }
        }
    }

    // ---------------- Ultra-Fast Non-Blocking Win32 Low-Level Hooks ----------------

    private void InstallHooks()
    {
        _mouseProc = MouseHookCallback;
        _keyboardProc = KeyboardHookCallback;
        IntPtr hMod = Win32Native.GetCurrentModuleHandle();

        _mouseHookId = Win32Native.SetWindowsHookEx(Win32Native.WH_MOUSE_LL, _mouseProc, hMod, 0);
        _keyboardHookId = Win32Native.SetWindowsHookEx(Win32Native.WH_KEYBOARD_LL, _keyboardProc, hMod, 0);
    }

    private void UninstallHooks()
    {
        if (_mouseHookId != IntPtr.Zero)
        {
            Win32Native.UnhookWindowsHookEx(_mouseHookId);
            _mouseHookId = IntPtr.Zero;
        }
        if (_keyboardHookId != IntPtr.Zero)
        {
            Win32Native.UnhookWindowsHookEx(_keyboardHookId);
            _keyboardHookId = IntPtr.Zero;
        }
    }

    private IntPtr MouseHookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode < 0 || !_isRunning || _isPaused)
            return Win32Native.CallNextHookEx(_mouseHookId, nCode, wParam, lParam);

        var hookStruct = Marshal.PtrToStructure<Win32Native.MSLLHOOKSTRUCT>(lParam);

        // Pass through injected events (e.g., our own SetCursorPos parking move)
        if ((hookStruct.flags & Win32Native.LLMHF_INJECTED) != 0)
        {
            if (_awaitingPark &&
                Math.Abs(hookStruct.pt.X - _parkX) <= 3 &&
                Math.Abs(hookStruct.pt.Y - _parkY) <= 3)
            {
                _awaitingPark = false;
            }
            return Win32Native.CallNextHookEx(_mouseHookId, nCode, wParam, lParam);
        }

        int msg = wParam.ToInt32();
        string currentTarget = _activePeerId;

        if (currentTarget == "HOST")
        {
            if (msg == Win32Native.WM_MOUSEMOVE && !_clients.IsEmpty)
            {
                var bounds = _cachedHostBounds;
                bool isDragging = Win32Native.IsLeftMouseButtonDown();

                if (isDragging && _settings.DragDropTransferEnabled)
                {
                    var dragEdge = Layout.TryResolveEdgeTransition(
                        "HOST", hookStruct.pt.X, hookStruct.pt.Y,
                        bounds.Left, bounds.Top, bounds.Width, bounds.Height, edgeThresholdPx: 14);
                    if (dragEdge is not null)
                    {
                        ScreenEdge hostEdge = ScreenLayoutManager.OppositeEdge(dragEdge.EntryEdge);
                        EdgeDragDetected?.Invoke(hostEdge, dragEdge.TargetPeer);
                    }
                    else
                    {
                        EdgeDragCleared?.Invoke();
                    }
                }
                else
                {
                    if (Environment.TickCount64 - _lastEdgeSwitchTicks > 200)
                    {
                        var transition = Layout.TryResolveEdgeTransition(
                            "HOST", hookStruct.pt.X, hookStruct.pt.Y,
                            bounds.Left, bounds.Top, bounds.Width, bounds.Height, edgeThresholdPx: 1);

                        if (transition is not null && !transition.TargetPeer.IsHost)
                        {
                            SwitchFocusToPeer(transition.TargetPeer.PeerId, transition.EntryEdge, transition.NormalizedPosition);
                            return (IntPtr)1;
                        }
                    }
                }
            }
            else if (msg == Win32Native.WM_LBUTTONUP)
            {
                EdgeDragCleared?.Invoke();
            }

            return Win32Native.CallNextHookEx(_mouseHookId, nCode, wParam, lParam);
        }

        // Active focus is on a Client PC: accumulate deltas / enqueue events in < 1 microsecond!
        switch (msg)
        {
            case Win32Native.WM_MOUSEMOVE:
                if (_awaitingPark)
                {
                    // Wait up to 60ms for SetCursorPos to reach (_parkX, _parkY) so we never send huge bogus edge deltas
                    if (Environment.TickCount64 - _parkRequestedTicks < 60)
                    {
                        if (Math.Abs(hookStruct.pt.X - _parkX) <= 3 && Math.Abs(hookStruct.pt.Y - _parkY) <= 3)
                            _awaitingPark = false;
                        return (IntPtr)1;
                    }
                    _awaitingPark = false;
                }

                int dx = hookStruct.pt.X - _parkX;
                int dy = hookStruct.pt.Y - _parkY;

                // Discard impossible single-tick teleport spikes (e.g. if cursor hadn't parked yet)
                if (dx != 0 || dy != 0)
                {
                    if (Math.Abs(dx) < 400 && Math.Abs(dy) < 400)
                    {
                        Interlocked.Add(ref _pendingDx, dx);
                        Interlocked.Add(ref _pendingDy, dy);
                        _moveSignal.Set();
                    }
                }
                return (IntPtr)1;

            case Win32Native.WM_LBUTTONDOWN:
                EnqueueInput(currentTarget, MessageType.MouseButton, PacketCodec.EncodeMouseButton(MouseButtonKind.Left, true));
                return (IntPtr)1;
            case Win32Native.WM_LBUTTONUP:
                EnqueueInput(currentTarget, MessageType.MouseButton, PacketCodec.EncodeMouseButton(MouseButtonKind.Left, false));
                return (IntPtr)1;
            case Win32Native.WM_RBUTTONDOWN:
                EnqueueInput(currentTarget, MessageType.MouseButton, PacketCodec.EncodeMouseButton(MouseButtonKind.Right, true));
                return (IntPtr)1;
            case Win32Native.WM_RBUTTONUP:
                EnqueueInput(currentTarget, MessageType.MouseButton, PacketCodec.EncodeMouseButton(MouseButtonKind.Right, false));
                return (IntPtr)1;
            case Win32Native.WM_MBUTTONDOWN:
                EnqueueInput(currentTarget, MessageType.MouseButton, PacketCodec.EncodeMouseButton(MouseButtonKind.Middle, true));
                return (IntPtr)1;
            case Win32Native.WM_MBUTTONUP:
                EnqueueInput(currentTarget, MessageType.MouseButton, PacketCodec.EncodeMouseButton(MouseButtonKind.Middle, false));
                return (IntPtr)1;
            case Win32Native.WM_XBUTTONDOWN:
            case Win32Native.WM_XBUTTONUP:
                int xBtn = (int)((hookStruct.mouseData >> 16) & 0xFFFF);
                var kind = xBtn == 2 ? MouseButtonKind.XButton2 : MouseButtonKind.XButton1;
                EnqueueInput(currentTarget, MessageType.MouseButton, PacketCodec.EncodeMouseButton(kind, msg == Win32Native.WM_XBUTTONDOWN));
                return (IntPtr)1;
            case Win32Native.WM_MOUSEWHEEL:
            case Win32Native.WM_MOUSEHWHEEL:
                short wheelDelta = unchecked((short)((hookStruct.mouseData >> 16) & 0xFFFF));
                EnqueueInput(currentTarget, MessageType.MouseWheel, PacketCodec.EncodeMouseWheel(wheelDelta, msg == Win32Native.WM_MOUSEHWHEEL));
                return (IntPtr)1;
        }

        return Win32Native.CallNextHookEx(_mouseHookId, nCode, wParam, lParam);
    }

    private IntPtr KeyboardHookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode < 0 || !_isRunning || _isPaused)
            return Win32Native.CallNextHookEx(_keyboardHookId, nCode, wParam, lParam);

        var hookStruct = Marshal.PtrToStructure<Win32Native.KBDLLHOOKSTRUCT>(lParam);

        if ((hookStruct.flags & Win32Native.LLKHF_INJECTED) != 0)
            return Win32Native.CallNextHookEx(_keyboardHookId, nCode, wParam, lParam);

        int msg = wParam.ToInt32();
        bool isKeyDown = msg == Win32Native.WM_KEYDOWN || msg == Win32Native.WM_SYSKEYDOWN;
        bool isKeyUp = msg == Win32Native.WM_KEYUP || msg == Win32Native.WM_SYSKEYUP;

        if (isKeyDown)
        {
            KeyModifiers mods = Win32Native.GetCurrentModifiers();

            if (_settings.ReturnToHostHotkey.Matches(mods, hookStruct.vkCode))
            {
                ReturnFocusToHost();
                return (IntPtr)1;
            }

            foreach (var client in _clients.Values)
            {
                if (client.Info.SwitchHotkey is not null && client.Info.SwitchHotkey.Matches(mods, hookStruct.vkCode))
                {
                    SwitchFocusToPeer(client.Info.PeerId);
                    return (IntPtr)1;
                }
            }
        }

        string currentTarget = _activePeerId;
        if (currentTarget != "HOST" && (isKeyDown || isKeyUp))
        {
            bool isExtended = (hookStruct.flags & Win32Native.LLKHF_EXTENDED) != 0;
            EnqueueInput(
                currentTarget,
                MessageType.KeyEvent,
                PacketCodec.EncodeKeyEvent(hookStruct.vkCode, hookStruct.scanCode, isKeyUp, isExtended));
            return (IntPtr)1;
        }

        return Win32Native.CallNextHookEx(_keyboardHookId, nCode, wParam, lParam);
    }

    private void UpdateFocusFlags(string focusedPeerId)
    {
        foreach (var peer in Layout.GetAllPeers())
            peer.HasFocus = peer.PeerId == focusedPeerId;
    }

    private void SavePeerPlacements()
    {
        foreach (var peer in Layout.GetAllPeers().Where(p => !p.IsHost))
        {
            var existing = _settings.SavedPeers.FirstOrDefault(s =>
                string.Equals(s.MachineName, peer.MachineName, StringComparison.OrdinalIgnoreCase));
            if (existing is null)
            {
                _settings.SavedPeers.Add(new SavedPeerPlacement
                {
                    MachineName = peer.MachineName,
                    GridX = peer.GridX,
                    GridY = peer.GridY,
                    SwitchHotkey = peer.SwitchHotkey?.Clone()
                });
            }
            else
            {
                existing.GridX = peer.GridX;
                existing.GridY = peer.GridY;
                existing.SwitchHotkey = peer.SwitchHotkey?.Clone();
            }
        }
        _settings.Save();
    }

    private string BuildStatusText()
    {
        if (!_isRunning) return "Stopped";
        if (_isPaused) return "Host (Paused)";
        int count = _clients.Count;
        string focusName = _activePeerId == "HOST"
            ? "Host"
            : (_clients.TryGetValue(_activePeerId, out var c) ? c.Info.MachineName : "Host");
        return count == 0
            ? $"Host Ready — Waiting for Clients (Port {_settings.TcpPort})"
            : $"Host Active — {count} Client(s) | Focus: {focusName}";
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
        _moveSignal.Dispose();
        _discovery.Dispose();
    }
}
