using BClick.Core.Models;

namespace BClick.Core.Layout;

public sealed record EdgeTransitionResult(
    PeerInfo TargetPeer,
    ScreenEdge EntryEdge,
    double NormalizedPosition);

/// <summary>
/// Manages the 2D grid arrangement of the Host (at 0,0) and connected Client PCs
/// (e.g., Left (-1,0), Right (1,0), Above (0,-1), Below (0,1), or arbitrary grid cells).
/// </summary>
public sealed class ScreenLayoutManager
{
    private readonly object _lock = new();
    private readonly Dictionary<string, PeerInfo> _peers = new();

    public PeerInfo HostPeer { get; }

    public ScreenLayoutManager(string hostMachineName, int hostWidth, int hostHeight)
    {
        HostPeer = new PeerInfo
        {
            PeerId = "HOST",
            MachineName = hostMachineName,
            ScreenWidth = hostWidth,
            ScreenHeight = hostHeight,
            GridX = 0,
            GridY = 0,
            IsHost = true,
            IsConnected = true,
            HasFocus = true
        };
        _peers[HostPeer.PeerId] = HostPeer;
    }

    public void UpdateHostScreen(int width, int height)
    {
        lock (_lock)
        {
            HostPeer.ScreenWidth = Math.Max(1, width);
            HostPeer.ScreenHeight = Math.Max(1, height);
        }
    }

    public IReadOnlyList<PeerInfo> GetAllPeers()
    {
        lock (_lock)
        {
            return _peers.Values.ToList();
        }
    }

    public PeerInfo? GetPeer(string peerId)
    {
        lock (_lock)
        {
            return _peers.TryGetValue(peerId, out var p) ? p : null;
        }
    }

    public void AddOrUpdateClient(PeerInfo peer, int? preferredX = null, int? preferredY = null)
    {
        lock (_lock)
        {
            if (preferredX.HasValue && preferredY.HasValue &&
                !(preferredX.Value == 0 && preferredY.Value == 0) &&
                !IsCellOccupied(preferredX.Value, preferredY.Value, peer.PeerId))
            {
                peer.GridX = preferredX.Value;
                peer.GridY = preferredY.Value;
            }
            else if (!_peers.ContainsKey(peer.PeerId) ||
                     (peer.GridX == 0 && peer.GridY == 0) ||
                     IsCellOccupied(peer.GridX, peer.GridY, peer.PeerId))
            {
                var (gx, gy) = FindFirstOpenSlot();
                peer.GridX = gx;
                peer.GridY = gy;
            }

            peer.IsHost = false;
            _peers[peer.PeerId] = peer;
        }
    }

    public bool RemoveClient(string peerId)
    {
        if (peerId == HostPeer.PeerId) return false;
        lock (_lock)
        {
            return _peers.Remove(peerId);
        }
    }

    public bool MoveClientToCell(string peerId, int gridX, int gridY)
    {
        if (peerId == HostPeer.PeerId) return false;
        if (gridX == 0 && gridY == 0) return false; // Host owns (0,0)

        lock (_lock)
        {
            if (!_peers.TryGetValue(peerId, out var peer)) return false;

            // If another client occupies the target cell, swap them!
            var occupant = _peers.Values.FirstOrDefault(p =>
                p.PeerId != peerId && p.GridX == gridX && p.GridY == gridY);
            if (occupant is not null)
            {
                occupant.GridX = peer.GridX;
                occupant.GridY = peer.GridY;
            }

            peer.GridX = gridX;
            peer.GridY = gridY;
            return true;
        }
    }

    public PeerInfo? GetNeighbor(string currentPeerId, ScreenEdge edge)
    {
        lock (_lock)
        {
            if (!_peers.TryGetValue(currentPeerId, out var current)) return null;

            var (dx, dy) = EdgeToDelta(edge);
            if (dx == 0 && dy == 0) return null;

            int targetX = current.GridX + dx;
            int targetY = current.GridY + dy;
            return _peers.Values.FirstOrDefault(p =>
                p.IsConnected && p.GridX == targetX && p.GridY == targetY);
        }
    }

    public IReadOnlyList<(ScreenEdge Edge, PeerInfo Neighbor)> GetNeighbors(string currentPeerId)
    {
        var result = new List<(ScreenEdge, PeerInfo)>();
        foreach (ScreenEdge edge in new[] { ScreenEdge.Left, ScreenEdge.Right, ScreenEdge.Top, ScreenEdge.Bottom })
        {
            var neighbor = GetNeighbor(currentPeerId, edge);
            if (neighbor is not null)
                result.Add((edge, neighbor));
        }
        return result;
    }

    /// <summary>
    /// Checks if the cursor on <paramref name="currentPeerId"/> has reached a screen edge
    /// that borders another connected PC, and computes the entry edge & normalized coordinate.
    /// </summary>
    public EdgeTransitionResult? TryResolveEdgeTransition(
        string currentPeerId,
        int cursorX,
        int cursorY,
        int screenLeft,
        int screenTop,
        int screenWidth,
        int screenHeight,
        int edgeThresholdPx = 1)
    {
        if (screenWidth <= 0 || screenHeight <= 0) return null;

        int right = screenLeft + screenWidth - 1;
        int bottom = screenTop + screenHeight - 1;

        ScreenEdge hitEdge = ScreenEdge.None;
        double normalized = 0.5;

        if (cursorX <= screenLeft + edgeThresholdPx)
        {
            hitEdge = ScreenEdge.Left;
            normalized = Math.Clamp((cursorY - screenTop) / (double)Math.Max(1, screenHeight - 1), 0.0, 1.0);
        }
        else if (cursorX >= right - edgeThresholdPx)
        {
            hitEdge = ScreenEdge.Right;
            normalized = Math.Clamp((cursorY - screenTop) / (double)Math.Max(1, screenHeight - 1), 0.0, 1.0);
        }
        else if (cursorY <= screenTop + edgeThresholdPx)
        {
            hitEdge = ScreenEdge.Top;
            normalized = Math.Clamp((cursorX - screenLeft) / (double)Math.Max(1, screenWidth - 1), 0.0, 1.0);
        }
        else if (cursorY >= bottom - edgeThresholdPx)
        {
            hitEdge = ScreenEdge.Bottom;
            normalized = Math.Clamp((cursorX - screenLeft) / (double)Math.Max(1, screenWidth - 1), 0.0, 1.0);
        }

        if (hitEdge == ScreenEdge.None) return null;

        var neighbor = GetNeighbor(currentPeerId, hitEdge);
        if (neighbor is null) return null;

        return new EdgeTransitionResult(neighbor, OppositeEdge(hitEdge), normalized);
    }

    /// <summary>
    /// Maps an entry edge and normalized position [0..1] into pixel coordinates inside the target screen,
    /// inset by <paramref name="insetPx"/> so the cursor does not immediately bounce back.
    /// </summary>
    public static (int X, int Y) ComputeEntryPoint(
        ScreenEdge entryEdge,
        double normalizedPosition,
        int screenLeft,
        int screenTop,
        int screenWidth,
        int screenHeight,
        int insetPx = 8)
    {
        double t = Math.Clamp(normalizedPosition, 0.0, 1.0);
        int right = screenLeft + Math.Max(1, screenWidth) - 1;
        int bottom = screenTop + Math.Max(1, screenHeight) - 1;

        return entryEdge switch
        {
            ScreenEdge.Left => (screenLeft + insetPx, screenTop + (int)Math.Round(t * (screenHeight - 1))),
            ScreenEdge.Right => (right - insetPx, screenTop + (int)Math.Round(t * (screenHeight - 1))),
            ScreenEdge.Top => (screenLeft + (int)Math.Round(t * (screenWidth - 1)), screenTop + insetPx),
            ScreenEdge.Bottom => (screenLeft + (int)Math.Round(t * (screenWidth - 1)), bottom - insetPx),
            _ => (screenLeft + screenWidth / 2, screenTop + screenHeight / 2)
        };
    }

    public static ScreenEdge OppositeEdge(ScreenEdge edge) => edge switch
    {
        ScreenEdge.Left => ScreenEdge.Right,
        ScreenEdge.Right => ScreenEdge.Left,
        ScreenEdge.Top => ScreenEdge.Bottom,
        ScreenEdge.Bottom => ScreenEdge.Top,
        _ => ScreenEdge.None
    };

    private static (int Dx, int Dy) EdgeToDelta(ScreenEdge edge) => edge switch
    {
        ScreenEdge.Left => (-1, 0),
        ScreenEdge.Right => (1, 0),
        ScreenEdge.Top => (0, -1),
        ScreenEdge.Bottom => (0, 1),
        _ => (0, 0)
    };

    private bool IsCellOccupied(int gx, int gy, string? excludePeerId = null)
    {
        return _peers.Values.Any(p => p.PeerId != excludePeerId && p.GridX == gx && p.GridY == gy);
    }

    private (int X, int Y) FindFirstOpenSlot()
    {
        (int, int)[] preferredOrder =
        {
            (1, 0),   // Right
            (-1, 0),  // Left
            (0, -1),  // Above
            (0, 1),   // Below
            (1, -1),
            (-1, -1),
            (1, 1),
            (-1, 1)
        };

        foreach (var slot in preferredOrder)
        {
            if (!IsCellOccupied(slot.Item1, slot.Item2))
                return slot;
        }

        for (int x = 2; x <= 10; x++)
        {
            if (!IsCellOccupied(x, 0))
                return (x, 0);
        }

        return (1, 0);
    }
}
