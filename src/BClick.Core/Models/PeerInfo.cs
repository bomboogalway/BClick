namespace BClick.Core.Models;

public sealed class PeerInfo
{
    public string PeerId { get; set; } = Guid.NewGuid().ToString("N");
    public string MachineName { get; set; } = string.Empty;
    public string IpAddress { get; set; } = string.Empty;
    public int UdpPort { get; set; }
    public int ScreenWidth { get; set; } = 1920;
    public int ScreenHeight { get; set; } = 1080;
    public int GridX { get; set; }
    public int GridY { get; set; }
    public bool IsHost { get; set; }
    public bool IsConnected { get; set; } = true;
    public bool HasFocus { get; set; }
    public int LatencyMs { get; set; }
    public HotkeyBinding? SwitchHotkey { get; set; }
    public DateTime ConnectedAtUtc { get; set; } = DateTime.UtcNow;

    public string ResolutionText => $"{ScreenWidth}×{ScreenHeight}";
    public string PositionLabel => (GridX, GridY) switch
    {
        (0, 0) => "Center (Host)",
        (-1, 0) => "Left",
        (1, 0) => "Right",
        (0, -1) => "Above",
        (0, 1) => "Below",
        _ => $"({GridX}, {GridY})"
    };
}

public sealed class DiscoveredHost
{
    public string MachineName { get; set; } = string.Empty;
    public string IpAddress { get; set; } = string.Empty;
    public int TcpPort { get; set; }
    public DateTime LastSeenUtc { get; set; } = DateTime.UtcNow;

    public string DisplayText => $"{MachineName} ({IpAddress}:{TcpPort})";
}
