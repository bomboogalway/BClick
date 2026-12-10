using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using BClick.Core.Layout;
using BClick.Core.Models;
using BClick.Core.Networking;
using BClick.Core.Protocol;
using BClick.Core.Security;

int passed = 0;
int failed = 0;

async Task RunTest(string name, Func<Task> test)
{
    try
    {
        await test();
        Console.WriteLine($"[PASS] {name}");
        passed++;
    }
    catch (Exception ex)
    {
        Console.WriteLine($"[FAIL] {name}: {ex.Message}");
        failed++;
    }
}

void Assert(bool condition, string message)
{
    if (!condition) throw new Exception(message);
}

await RunTest("CryptoSession: Paired AES-256-GCM TCP & UDP roundtrip + tamper detection", () =>
{
    var (host, client) = CryptoSession.CreatePairedForTesting("842910");
    using (host)
    using (client)
    {
        byte[] plain = Encoding.UTF8.GetBytes("Hello BClick LAN!");
        byte[] enc = host.EncryptTcp(plain);
        byte[] dec = client.DecryptTcp(enc);
        Assert(dec.SequenceEqual(plain), "TCP Host->Client decrypt mismatch.");

        byte[] encBack = client.EncryptTcp(plain);
        byte[] decBack = host.DecryptTcp(encBack);
        Assert(decBack.SequenceEqual(plain), "TCP Client->Host decrypt mismatch.");

        byte[] udpEnc = host.EncryptUdp(plain);
        byte[] udpDec = client.DecryptUdp(udpEnc);
        Assert(udpDec.SequenceEqual(plain), "UDP decrypt mismatch.");

        // Tamper with ciphertext
        udpEnc[^1] ^= 0xFF;
        bool threw = false;
        try { client.DecryptUdp(udpEnc); }
        catch (CryptographicException) { threw = true; }
        Assert(threw, "Tampered UDP packet should fail GCM authentication.");
    }
    return Task.CompletedTask;
});

await RunTest("CryptoSession + EncryptedTcpChannel: Full loopback handshake & framed messaging", async () =>
{
    using var listener = new TcpListener(IPAddress.Loopback, 0);
    listener.Start();
    int port = ((IPEndPoint)listener.LocalEndpoint).Port;

    var hostTask = Task.Run(async () =>
    {
        using var serverClient = await listener.AcceptTcpClientAsync();
        var crypto = await CryptoSession.PerformHostHandshakeAsync(serverClient.GetStream(), "SecretCode123", CancellationToken.None);
        using var channel = new EncryptedTcpChannel(serverClient, crypto);
        var frame = await channel.ReceiveAsync();
        Assert(frame.HasValue && frame.Value.Type == MessageType.ClipboardText, "Expected ClipboardText frame.");
        string text = PacketCodec.DecodeClipboardText(frame!.Value.Payload);
        await channel.SendAsync(MessageType.ClipboardText, PacketCodec.EncodeClipboardText("ECHO:" + text));
    });

    using var tcpClient = new TcpClient();
    await tcpClient.ConnectAsync(IPAddress.Loopback, port);
    var clientCrypto = await CryptoSession.PerformClientHandshakeAsync(tcpClient.GetStream(), "SecretCode123", CancellationToken.None);
    using var clientChannel = new EncryptedTcpChannel(tcpClient, clientCrypto);
    await clientChannel.SendAsync(MessageType.ClipboardText, PacketCodec.EncodeClipboardText("Ping!"));
    var reply = await clientChannel.ReceiveAsync();

    Assert(reply.HasValue && PacketCodec.DecodeClipboardText(reply.Value.Payload) == "ECHO:Ping!", "Expected echoed encrypted clipboard text.");
    await hostTask;
});

await RunTest("CryptoSession: Wrong pairing code rejected", async () =>
{
    using var listener = new TcpListener(IPAddress.Loopback, 0);
    listener.Start();
    int port = ((IPEndPoint)listener.LocalEndpoint).Port;

    var hostTask = Task.Run(async () =>
    {
        using var serverClient = await listener.AcceptTcpClientAsync();
        bool rejected = false;
        try
        {
            await CryptoSession.PerformHostHandshakeAsync(serverClient.GetStream(), "CorrectCode", CancellationToken.None);
        }
        catch (UnauthorizedAccessException)
        {
            rejected = true;
        }
        Assert(rejected, "Host should reject wrong pairing code.");
    });

    using var tcpClient = new TcpClient();
    await tcpClient.ConnectAsync(IPAddress.Loopback, port);
    bool clientRejected = false;
    try
    {
        await CryptoSession.PerformClientHandshakeAsync(tcpClient.GetStream(), "WrongCode", CancellationToken.None);
    }
    catch (UnauthorizedAccessException)
    {
        clientRejected = true;
    }

    Assert(clientRejected, "Client should see rejection on wrong pairing code.");
    await hostTask;
});

await RunTest("ScreenLayoutManager: Edge transition & coordinate mapping", () =>
{
    var layout = new ScreenLayoutManager("HOST-PC", 1920, 1080);
    var rightClient = new PeerInfo { PeerId = "C1", MachineName = "LAPTOP", ScreenWidth = 2560, ScreenHeight = 1440 };
    layout.AddOrUpdateClient(rightClient, preferredX: 1, preferredY: 0);

    var transition = layout.TryResolveEdgeTransition("HOST", 1919, 540, 0, 0, 1920, 1080);
    Assert(transition is not null, "Should detect right edge transition.");
    Assert(transition!.TargetPeer.PeerId == "C1", "Target peer should be C1.");
    Assert(transition.EntryEdge == ScreenEdge.Left, "Entry edge on C1 should be Left.");
    Assert(Math.Abs(transition.NormalizedPosition - 0.5) < 0.01, "Normalized Y should be ~0.5.");

    var (ex, ey) = ScreenLayoutManager.ComputeEntryPoint(transition.EntryEdge, transition.NormalizedPosition, 0, 0, 2560, 1440, insetPx: 10);
    Assert(ex == 10, $"Expected entry X=10, got {ex}");
    Assert(Math.Abs(ey - 720) <= 2, $"Expected entry Y~720, got {ey}");

    // Move C1 to Above (0, -1)
    Assert(layout.MoveClientToCell("C1", 0, -1), "MoveClientToCell should succeed.");
    var topTrans = layout.TryResolveEdgeTransition("HOST", 960, 0, 0, 0, 1920, 1080);
    Assert(topTrans is not null && topTrans.TargetPeer.PeerId == "C1" && topTrans.EntryEdge == ScreenEdge.Bottom,
        "Top edge should transition to C1 at Bottom.");
    return Task.CompletedTask;
});

await RunTest("PacketCodec & HotkeyBinding: Roundtrip serialization", () =>
{
    var udpBytes = PacketCodec.EncodeMouseMoveUdp(42, -15, 27);
    var (seq, dx, dy) = PacketCodec.DecodeMouseMoveUdp(udpBytes);
    Assert(seq == 42 && dx == -15 && dy == 27, "MouseMoveUdp roundtrip failed.");

    var offerBytes = PacketCodec.EncodeFileOffer("tx1", "report.pdf", 123456789);
    var (tid, fname, fsize) = PacketCodec.DecodeFileOffer(offerBytes);
    Assert(tid == "tx1" && fname == "report.pdf" && fsize == 123456789, "FileOffer roundtrip failed.");

    var hk = new HotkeyBinding(KeyModifiers.Control | KeyModifiers.Alt, 0x24);
    Assert(hk.ToString() == "Ctrl+Alt+Home", $"Unexpected hotkey string: {hk}");
    Assert(hk.Matches(KeyModifiers.Control | KeyModifiers.Alt, 0x24), "Hotkey match failed.");
    return Task.CompletedTask;
});

Console.WriteLine($"\nSummary: {passed} passed, {failed} failed.");
return failed == 0 ? 0 : 1;
