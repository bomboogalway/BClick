using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using BClick.Core.Models;

namespace BClick.Core.Networking;

/// <summary>
/// LAN auto-discovery using UDP broadcast beacons so Clients can find Hosts
/// without manual IP entry. Never broadcasts pairing codes or sensitive data.
/// </summary>
public sealed class LanDiscoveryService : IDisposable
{
    private sealed record BeaconPayload(string Magic, int Version, string MachineName, int TcpPort);

    private CancellationTokenSource? _cts;
    private Task? _workerTask;
    private readonly Dictionary<string, DiscoveredHost> _hosts = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _lock = new();

    public event Action<IReadOnlyList<DiscoveredHost>>? HostsUpdated;

    public void StartHostBeacon(string machineName, int tcpPort, int discoveryPort)
    {
        Stop();
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;

        _workerTask = Task.Run(async () =>
        {
            using var udp = new UdpClient();
            udp.EnableBroadcast = true;
            var endpoint = new IPEndPoint(IPAddress.Broadcast, discoveryPort);
            var payload = new BeaconPayload("BCLK_HOST", 1, machineName, tcpPort);
            byte[] bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload));

            while (!ct.IsCancellationRequested)
            {
                try
                {
                    await udp.SendAsync(bytes, bytes.Length, endpoint).ConfigureAwait(false);
                }
                catch { }

                try
                {
                    await Task.Delay(2000, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }, ct);
    }

    public void StartClientListener(int discoveryPort)
    {
        Stop();
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;

        _workerTask = Task.Run(async () =>
        {
            using var udp = new UdpClient();
            udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            udp.Client.Bind(new IPEndPoint(IPAddress.Any, discoveryPort));

            // Background pruner for stale hosts
            _ = Task.Run(async () =>
            {
                while (!ct.IsCancellationRequested)
                {
                    try { await Task.Delay(3000, ct).ConfigureAwait(false); }
                    catch (OperationCanceledException) { break; }

                    bool changed = false;
                    List<DiscoveredHost> snapshot;
                    lock (_lock)
                    {
                        var cutoff = DateTime.UtcNow.AddSeconds(-8);
                        var stale = _hosts.Where(kv => kv.Value.LastSeenUtc < cutoff).Select(kv => kv.Key).ToList();
                        foreach (var key in stale)
                        {
                            _hosts.Remove(key);
                            changed = true;
                        }
                        snapshot = _hosts.Values.OrderBy(h => h.MachineName).ToList();
                    }

                    if (changed)
                        HostsUpdated?.Invoke(snapshot);
                }
            }, ct);

            while (!ct.IsCancellationRequested)
            {
                try
                {
                    var result = await udp.ReceiveAsync(ct).ConfigureAwait(false);
                    string json = Encoding.UTF8.GetString(result.Buffer);
                    var beacon = JsonSerializer.Deserialize<BeaconPayload>(json);
                    if (beacon is null || beacon.Magic != "BCLK_HOST" || beacon.Version != 1)
                        continue;

                    string ip = result.RemoteEndPoint.Address.ToString();
                    string key = $"{ip}:{beacon.TcpPort}";

                    List<DiscoveredHost> snapshot;
                    lock (_lock)
                    {
                        _hosts[key] = new DiscoveredHost
                        {
                            MachineName = beacon.MachineName,
                            IpAddress = ip,
                            TcpPort = beacon.TcpPort,
                            LastSeenUtc = DateTime.UtcNow
                        };
                        snapshot = _hosts.Values.OrderBy(h => h.MachineName).ToList();
                    }

                    HostsUpdated?.Invoke(snapshot);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch { }
            }
        }, ct);
    }

    public void Stop()
    {
        try { _cts?.Cancel(); } catch { }
        _cts?.Dispose();
        _cts = null;
        _workerTask = null;

        lock (_lock)
        {
            _hosts.Clear();
        }
    }

    public static IReadOnlyList<string> GetLocalLanIPv4Addresses()
    {
        var results = new List<string>();
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up)
                    continue;
                if (ni.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
                    continue;

                foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                {
                    if (ua.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(ua.Address))
                    {
                        results.Add(ua.Address.ToString());
                    }
                }
            }
        }
        catch { }

        return results.Count > 0 ? results : new[] { "127.0.0.1" };
    }

    public void Dispose() => Stop();
}
