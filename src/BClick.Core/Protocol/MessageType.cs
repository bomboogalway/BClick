namespace BClick.Core.Protocol;

public enum MessageType : byte
{
    // Reliable TCP control & input
    PeerInfoUpdate = 1,
    FocusEnter = 2,
    FocusLeave = 3,
    MouseButton = 4,
    MouseWheel = 5,
    KeyEvent = 6,
    MouseMoveTcp = 7,

    // Clipboard sync
    ClipboardText = 10,
    ClipboardImage = 11,

    // File transfer (drag-and-drop)
    FileTransferOffer = 20,
    FileTransferChunk = 21,
    FileTransferComplete = 22,
    FileTransferCancel = 23,

    // System sync
    SystemCommand = 30,

    // Keep-alive & RTT measurement
    Heartbeat = 40,
    HeartbeatAck = 41,

    // Low-latency UDP pointer movement & firewall punch
    MouseMoveUdp = 100,
    UdpPing = 101
}
