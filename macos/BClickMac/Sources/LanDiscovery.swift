import Foundation
import Darwin

struct DiscoveredHost: Equatable {
    let machineName: String
    let ipAddress: String
    let tcpPort: Int
    var lastSeen: Date

    var displayText: String { "\(machineName) (\(ipAddress):\(tcpPort))" }
}

private struct BeaconPayload: Codable {
    let Magic: String
    let Version: Int
    let MachineName: String
    let TcpPort: Int
}

/// LAN auto-discovery using UDP port 24801, wire-compatible with Windows LanDiscoveryService.
final class LanDiscoveryService {
    private var running = false
    private var sockFd: Int32 = -1
    private var hosts: [String: DiscoveredHost] = [:]
    private let lock = NSLock()
    var onHostsUpdated: (([DiscoveredHost]) -> Void)?

    func startClientListener(discoveryPort: UInt16 = 24801) {
        stop()
        running = true

        DispatchQueue.global(qos: .utility).async { [weak self] in
            guard let self = self else { return }
            let fd = socket(AF_INET, SOCK_DGRAM, IPPROTO_UDP)
            guard fd >= 0 else { return }
            self.sockFd = fd

            var yes: Int32 = 1
            setsockopt(fd, SOL_SOCKET, SO_REUSEADDR, &yes, socklen_t(MemoryLayout<Int32>.size))
            setsockopt(fd, SOL_SOCKET, SO_REUSEPORT, &yes, socklen_t(MemoryLayout<Int32>.size))

            var tv = timeval(tv_sec: 1, tv_usec: 0)
            setsockopt(fd, SOL_SOCKET, SO_RCVTIMEO, &tv, socklen_t(MemoryLayout<timeval>.size))

            var addr = sockaddr_in()
            addr.sin_len = UInt8(MemoryLayout<sockaddr_in>.size)
            addr.sin_family = sa_family_t(AF_INET)
            addr.sin_port = discoveryPort.bigEndian
            addr.sin_addr = in_addr(s_addr: INADDR_ANY)

            let bindRes = withUnsafePointer(to: &addr) {
                $0.withMemoryRebound(to: sockaddr.self, capacity: 1) {
                    Darwin.bind(fd, $0, socklen_t(MemoryLayout<sockaddr_in>.size))
                }
            }
            guard bindRes == 0 else {
                close(fd)
                return
            }

            var buf = [UInt8](repeating: 0, count: 2048)
            while self.running {
                var srcAddr = sockaddr_in()
                var srcLen = socklen_t(MemoryLayout<sockaddr_in>.size)
                let n = withUnsafeMutablePointer(to: &srcAddr) {
                    $0.withMemoryRebound(to: sockaddr.self, capacity: 1) {
                        recvfrom(fd, &buf, buf.count, 0, $0, &srcLen)
                    }
                }
                if n > 0 {
                    let data = Data(buf[0..<n])
                    if let beacon = try? JSONDecoder().decode(BeaconPayload.self, from: data),
                       beacon.Magic == "BCLK_HOST", beacon.Version == 1 {
                        var ipBuf = [CChar](repeating: 0, count: Int(INET_ADDRSTRLEN))
                        var sAddr = srcAddr.sin_addr
                        inet_ntop(AF_INET, &sAddr, &ipBuf, socklen_t(INET_ADDRSTRLEN))
                        let ip = String(cString: ipBuf)
                        let key = "\(ip):\(beacon.TcpPort)"

                        self.lock.lock()
                        self.hosts[key] = DiscoveredHost(
                            machineName: beacon.MachineName,
                            ipAddress: ip,
                            tcpPort: beacon.TcpPort,
                            lastSeen: Date()
                        )
                        let list = Array(self.hosts.values).sorted { $0.machineName < $1.machineName }
                        self.lock.unlock()
                        DispatchQueue.main.async { self.onHostsUpdated?(list) }
                    }
                }

                // Prune stale hosts older than 8 seconds
                let cutoff = Date().addingTimeInterval(-8)
                self.lock.lock()
                let before = self.hosts.count
                self.hosts = self.hosts.filter { $0.value.lastSeen >= cutoff }
                let changed = self.hosts.count != before
                let list = Array(self.hosts.values).sorted { $0.machineName < $1.machineName }
                self.lock.unlock()
                if changed {
                    DispatchQueue.main.async { self.onHostsUpdated?(list) }
                }
            }
            close(fd)
        }
    }

    func startHostBeacon(machineName: String, tcpPort: Int, discoveryPort: UInt16 = 24801) {
        stop()
        running = true

        DispatchQueue.global(qos: .utility).async { [weak self] in
            guard let self = self else { return }
            let fd = socket(AF_INET, SOCK_DGRAM, IPPROTO_UDP)
            guard fd >= 0 else { return }
            self.sockFd = fd

            var yes: Int32 = 1
            setsockopt(fd, SOL_SOCKET, SO_BROADCAST, &yes, socklen_t(MemoryLayout<Int32>.size))

            var dst = sockaddr_in()
            dst.sin_len = UInt8(MemoryLayout<sockaddr_in>.size)
            dst.sin_family = sa_family_t(AF_INET)
            dst.sin_port = discoveryPort.bigEndian
            dst.sin_addr = in_addr(s_addr: INADDR_BROADCAST)

            let payload = BeaconPayload(Magic: "BCLK_HOST", Version: 1, MachineName: machineName, TcpPort: tcpPort)
            guard let data = try? JSONEncoder().encode(payload) else {
                close(fd)
                return
            }

            while self.running {
                data.withUnsafeBytes { raw in
                    _ = withUnsafePointer(to: &dst) {
                        $0.withMemoryRebound(to: sockaddr.self, capacity: 1) {
                            sendto(fd, raw.baseAddress, data.count, 0, $0, socklen_t(MemoryLayout<sockaddr_in>.size))
                        }
                    }
                }
                Thread.sleep(forTimeInterval: 2.0)
            }
            close(fd)
        }
    }

    func stop() {
        running = false
        if sockFd >= 0 {
            close(sockFd)
            sockFd = -1
        }
        lock.lock()
        hosts.removeAll()
        lock.unlock()
    }

    static func localLanIPv4() -> String {
        var ifaddr: UnsafeMutablePointer<ifaddrs>?
        guard getifaddrs(&ifaddr) == 0, let first = ifaddr else { return "127.0.0.1" }
        defer { freeifaddrs(ifaddr) }

        var ptr: UnsafeMutablePointer<ifaddrs>? = first
        while let cur = ptr {
            let flags = Int32(cur.pointee.ifa_flags)
            let isUp = (flags & (IFF_UP | IFF_RUNNING)) == (IFF_UP | IFF_RUNNING)
            let isLoop = (flags & IFF_LOOPBACK) != 0
            if isUp && !isLoop, let addr = cur.pointee.ifa_addr, addr.pointee.sa_family == UInt8(AF_INET) {
                var host = [CChar](repeating: 0, count: Int(NI_MAXHOST))
                if getnameinfo(addr, socklen_t(addr.pointee.sa_len), &host, socklen_t(host.count), nil, 0, NI_NUMERICHOST) == 0 {
                    let ip = String(cString: host)
                    if !ip.hasPrefix("169.254.") { return ip }
                }
            }
            ptr = cur.pointee.ifa_next
        }
        return "127.0.0.1"
    }
}
