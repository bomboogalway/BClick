import Foundation
import Darwin
import CoreGraphics

/// Full encrypted BClick Client controller for macOS 10.15 Catalina+.
/// Connects to a Windows (or macOS) BClick Host over AES-256-GCM TCP + 2-way verified UDP,
/// injects mouse/keyboard via CGEvent, syncs clipboard, and streams files up to 5 GB.
final class BClickMacClient {
    private var tcpFd: Int32 = -1
    private var udpFd: Int32 = -1
    private var crypto: CryptoSession?
    private var connected = false
    private let sendLock = NSLock()
    private let cursorLock = NSLock()

    private var hasFocus = false
    private var focusEnteredTime: TimeInterval = 0
    private var lastEdgeNotifyTime: TimeInterval = 0
    private var cursorX: Double = 0
    private var cursorY: Double = 0
    private var screenBounds: CGRect = MacInputEngine.mainScreenBounds()

    private var hostIp: String = ""
    private var hostUdpPort: UInt16 = 0
    private var udpVerified = false
    private var lastUdpSeq: UInt32 = 0
    private var hasUdpSeq = false

    let input = MacInputEngine()
    let clipboard: MacClipboardService
    let fileTransfer: MacFileTransferService

    var isConnected: Bool { connected }
    var onStatusChanged: ((String, Bool) -> Void)?
    var onLog: ((String) -> Void)?

    init(clipboard: MacClipboardService, fileTransfer: MacFileTransferService) {
        self.clipboard = clipboard
        self.fileTransfer = fileTransfer
    }

    func connect(host: String, port: UInt16, pairingCode: String, machineName: String) {
        disconnect()
        onStatusChanged?("Connecting to \(host):\(port)...", false)
        onLog?("Connecting to Host \(host):\(port)...")

        DispatchQueue.global(qos: .userInitiated).async { [weak self] in
            guard let self = self else { return }
            do {
                let fd = try self.openTcpSocket(host: host, port: port)
                self.tcpFd = fd
                self.hostIp = host

                let session = try CryptoSession.performClientHandshake(
                    readExact: { try self.readExact(fd: fd, count: $0) },
                    writeAll: { try self.writeAll(fd: fd, data: $0) },
                    pairingCode: pairingCode
                )
                self.crypto = session
                self.connected = true

                // Bind local UDP socket for low-latency pointer deltas
                let (uFd, localUdpPort) = self.openUdpSocket()
                self.udpFd = uFd

                self.screenBounds = MacInputEngine.mainScreenBounds()
                let peerPayload = PacketCodec.encodePeerInfo(
                    machineName: machineName,
                    width: Int32(self.screenBounds.width),
                    height: Int32(self.screenBounds.height),
                    udpPort: Int32(localUdpPort)
                )
                try self.sendTcpFrame(.peerInfoUpdate, peerPayload)

                DispatchQueue.main.async {
                    self.onStatusChanged?("Connected to \(host):\(port) (AES-256-GCM)", true)
                    self.onLog?("Authenticated & connected to Host \(host):\(port) (UDP \(localUdpPort)).")
                }

                if uFd >= 0 {
                    DispatchQueue.global(qos: .userInteractive).async { self.udpReceiveLoop(fd: uFd, crypto: session) }
                    DispatchQueue.global(qos: .utility).async { self.udpPingLoop(fd: uFd, crypto: session) }
                }

                self.tcpReceiveLoop(fd: fd, crypto: session)
            } catch {
                self.disconnect()
                DispatchQueue.main.async {
                    self.onStatusChanged?("Connection failed: \(error.localizedDescription)", false)
                    self.onLog?("Connection failed: \(error.localizedDescription)")
                }
            }
        }
    }

    func disconnect() {
        let wasConnected = connected
        connected = false
        hasFocus = false
        udpVerified = false
        hostUdpPort = 0
        input.releaseAllModifiers()

        if tcpFd >= 0 { close(tcpFd); tcpFd = -1 }
        if udpFd >= 0 { close(udpFd); udpFd = -1 }
        crypto = nil

        if wasConnected {
            DispatchQueue.main.async {
                self.onStatusChanged?("Disconnected", false)
                self.onLog?("Disconnected from Host.")
            }
        }
    }

    func sendClipboardText(_ text: String) {
        guard connected else { return }
        DispatchQueue.global(qos: .utility).async {
            try? self.sendTcpFrame(.clipboardText, Data(text.utf8))
        }
    }

    func sendClipboardImage(_ png: Data) {
        guard connected else { return }
        DispatchQueue.global(qos: .utility).async {
            try? self.sendTcpFrame(.clipboardImage, png)
        }
    }

    func sendFiles(_ urls: [URL]) {
        guard connected else { return }
        DispatchQueue.global(qos: .utility).async { [weak self] in
            guard let self = self else { return }
            for url in urls {
                var isDir: ObjCBool = false
                guard FileManager.default.fileExists(atPath: url.path, isDirectory: &isDir), !isDir.boolValue else { continue }
                guard let attrs = try? FileManager.default.attributesOfItem(atPath: url.path),
                      let size = (attrs[.size] as? NSNumber)?.int64Value else { continue }
                if size > PacketCodec.maxFileTransferBytes {
                    DispatchQueue.main.async { self.onLog?("Skipped '\(url.lastPathComponent)': exceeds 5 GB limit.") }
                    continue
                }

                let tid = UUID().uuidString.replacingOccurrences(of: "-", with: "")
                DispatchQueue.main.async {
                    self.onLog?("Sending '\(url.lastPathComponent)' (\(self.fileTransfer.formatBytes(size)))...")
                }

                do {
                    try self.sendTcpFrame(.fileTransferOffer, PacketCodec.encodeFileOffer(transferId: tid, fileName: url.lastPathComponent, fileSize: size))
                    let fh = try FileHandle(forReadingFrom: url)
                    defer { fh.closeFile() }
                    var offset: Int64 = 0
                    while self.connected {
                        let chunk = fh.readData(ofLength: PacketCodec.fileChunkSize)
                        if chunk.isEmpty { break }
                        try self.sendTcpFrame(.fileTransferChunk, PacketCodec.encodeFileChunk(transferId: tid, offset: offset, chunk: chunk))
                        offset += Int64(chunk.count)
                    }
                    try self.sendTcpFrame(.fileTransferComplete, Data(tid.utf8))
                    DispatchQueue.main.async { self.onLog?("Sent '\(url.lastPathComponent)' to Host.") }
                } catch {
                    try? self.sendTcpFrame(.fileTransferCancel, Data(tid.utf8))
                    DispatchQueue.main.async { self.onLog?("Failed sending '\(url.lastPathComponent)': \(error.localizedDescription)") }
                }
            }
        }
    }

    // ---------------- Internal Loops ----------------

    private func tcpReceiveLoop(fd: Int32, crypto: CryptoSession) {
        while connected {
            do {
                let header = try readExact(fd: fd, count: 4)
                let len = Int(header.withUnsafeBytes { Int32(littleEndian: $0.load(as: Int32.self)) })
                guard len >= CryptoSession.nonceSize + CryptoSession.tagSize + 1,
                      len <= PacketCodec.maxTcpPayloadBytes + CryptoSession.nonceSize + CryptoSession.tagSize + 1 else {
                    break
                }
                let encrypted = try readExact(fd: fd, count: len)
                let plain = try crypto.decryptTcp(encrypted)
                if let frame = PacketCodec.decodeFrame(plain) {
                    handleFrame(frame)
                }
            } catch {
                break
            }
        }
        disconnect()
    }

    private func handleFrame(_ frame: PacketFrame) {
        switch frame.type {
        case .peerInfoUpdate:
            if let (hostName, _, _, udpPort, _, _) = PacketCodec.decodePeerInfo(frame.payload) {
                if udpPort > 0 { hostUdpPort = UInt16(udpPort) }
                DispatchQueue.main.async {
                    self.onStatusChanged?("Connected to Host '\(hostName)'", true)
                    self.onLog?("Host identified as '\(hostName)' (UDP \(udpPort)).")
                }
            }

        case .focusEnter:
            if let (edge, norm) = PacketCodec.decodeFocusTransition(frame.payload) {
                cursorLock.lock()
                screenBounds = MacInputEngine.mainScreenBounds()
                let t = max(0.0, min(1.0, norm))
                let inset = 14.0
                switch edge {
                case .left:
                    cursorX = Double(screenBounds.minX) + inset
                    cursorY = Double(screenBounds.minY) + t * Double(screenBounds.height - 1)
                case .right:
                    cursorX = Double(screenBounds.maxX - 1) - inset
                    cursorY = Double(screenBounds.minY) + t * Double(screenBounds.height - 1)
                case .top:
                    cursorX = Double(screenBounds.minX) + t * Double(screenBounds.width - 1)
                    cursorY = Double(screenBounds.minY) + inset
                case .bottom:
                    cursorX = Double(screenBounds.minX) + t * Double(screenBounds.width - 1)
                    cursorY = Double(screenBounds.maxY - 1) - inset
                case .none:
                    cursorX = Double(screenBounds.midX)
                    cursorY = Double(screenBounds.midY)
                }
                let pt = CGPoint(x: cursorX, y: cursorY)
                focusEnteredTime = Date().timeIntervalSinceReferenceDate
                hasFocus = true
                hasUdpSeq = false
                cursorLock.unlock()
                input.moveMouse(to: pt)
            }

        case .focusLeave:
            hasFocus = false
            input.releaseAllModifiers()

        case .mouseMoveTcp:
            if let (_, dx, dy) = PacketCodec.decodeMouseMove(frame.payload) {
                handleMouseDelta(dx: Int(dx), dy: Int(dy))
            }

        case .mouseButton:
            if let (btn, isDown) = PacketCodec.decodeMouseButton(frame.payload) {
                cursorLock.lock()
                let pt = CGPoint(x: cursorX, y: cursorY)
                cursorLock.unlock()
                input.injectMouseButton(btn, isDown: isDown, at: pt)
            }

        case .mouseWheel:
            if let (delta, isHoriz) = PacketCodec.decodeMouseWheel(frame.payload) {
                input.injectMouseWheel(delta: delta, isHorizontal: isHoriz)
            }

        case .keyEvent:
            if let (vk, _, isUp, _) = PacketCodec.decodeKeyEvent(frame.payload) {
                input.injectKey(windowsVK: vk, isKeyUp: isUp)
            }

        case .clipboardText:
            if let text = String(data: frame.payload, encoding: .utf8) {
                clipboard.applyRemoteText(text)
            }

        case .clipboardImage:
            clipboard.applyRemoteImage(frame.payload)

        case .fileTransferOffer:
            fileTransfer.handleOffer(frame.payload)
        case .fileTransferChunk:
            fileTransfer.handleChunk(frame.payload)
        case .fileTransferComplete:
            fileTransfer.handleComplete(frame.payload)
        case .fileTransferCancel:
            fileTransfer.handleCancel(frame.payload)

        case .systemCommand:
            if let first = frame.payload.first, let cmd = SystemCommandKind(rawValue: first) {
                if cmd == .lockWorkStation { MacInputEngine.lockScreen() }
                else if cmd == .startScreenSaver { MacInputEngine.startScreenSaver() }
            }

        case .heartbeat:
            try? sendTcpFrame(.heartbeatAck, frame.payload)

        default:
            break
        }
    }

    private func handleMouseDelta(dx: Int, dy: Int) {
        guard hasFocus else { return }

        var hitEdge: ScreenEdge = .none
        var norm = 0.5
        var targetPoint = CGPoint.zero

        cursorLock.lock()
        guard hasFocus else { cursorLock.unlock(); return }
        let minX = Double(screenBounds.minX)
        let minY = Double(screenBounds.minY)
        let maxX = Double(screenBounds.maxX - 1)
        let maxY = Double(screenBounds.maxY - 1)

        cursorX += Double(dx)
        cursorY += Double(dy)

        let now = Date().timeIntervalSinceReferenceDate
        if now - focusEnteredTime >= 0.15 {
            if cursorX < minX && dx < 0 {
                hitEdge = .left
                norm = max(0, min(1, (cursorY - minY) / max(1, maxY - minY)))
            } else if cursorX > maxX && dx > 0 {
                hitEdge = .right
                norm = max(0, min(1, (cursorY - minY) / max(1, maxY - minY)))
            } else if cursorY < minY && dy < 0 {
                hitEdge = .top
                norm = max(0, min(1, (cursorX - minX) / max(1, maxX - minX)))
            } else if cursorY > maxY && dy > 0 {
                hitEdge = .bottom
                norm = max(0, min(1, (cursorX - minX) / max(1, maxX - minX)))
            }
        }

        cursorX = max(minX, min(maxX, cursorX))
        cursorY = max(minY, min(maxY, cursorY))
        targetPoint = CGPoint(x: cursorX, y: cursorY)
        cursorLock.unlock()

        input.moveMouse(to: targetPoint)

        if hitEdge != .none && now - lastEdgeNotifyTime >= 0.12 {
            lastEdgeNotifyTime = now
            try? sendTcpFrame(.focusLeave, PacketCodec.encodeFocusTransition(edge: hitEdge, normalized: norm))
        }
    }

    private func udpPingLoop(fd: Int32, crypto: CryptoSession) {
        while connected {
            let port = hostUdpPort
            if port > 0, let enc = try? crypto.encryptUdp(PacketCodec.encodeFrame(.udpPing)) {
                var dst = sockaddr_in()
                dst.sin_len = UInt8(MemoryLayout<sockaddr_in>.size)
                dst.sin_family = sa_family_t(AF_INET)
                dst.sin_port = port.bigEndian
                inet_pton(AF_INET, hostIp, &dst.sin_addr)
                enc.withUnsafeBytes { raw in
                    _ = withUnsafePointer(to: &dst) {
                        $0.withMemoryRebound(to: sockaddr.self, capacity: 1) {
                            sendto(fd, raw.baseAddress, enc.count, 0, $0, socklen_t(MemoryLayout<sockaddr_in>.size))
                        }
                    }
                }
            }
            Thread.sleep(forTimeInterval: 3.0)
        }
    }

    private func udpReceiveLoop(fd: Int32, crypto: CryptoSession) {
        var buf = [UInt8](repeating: 0, count: 1024)
        while connected {
            let n = recv(fd, &buf, buf.count, 0)
            guard n > 0 else { continue }
            guard let plain = try? crypto.decryptUdp(Data(buf[0..<n])),
                  let frame = PacketCodec.decodeFrame(plain) else { continue }

            if frame.type == .udpPing {
                if !udpVerified {
                    udpVerified = true
                    try? sendTcpFrame(.udpPing, Data())
                    DispatchQueue.main.async { self.onLog?("2-way UDP pointer channel verified with Host.") }
                }
            } else if frame.type == .mouseMoveUdp,
                      let (seq, dx, dy) = PacketCodec.decodeMouseMove(frame.payload) {
                if hasUdpSeq && Int32(bitPattern: seq &- lastUdpSeq) <= 0 { continue }
                lastUdpSeq = seq
                hasUdpSeq = true
                handleMouseDelta(dx: Int(dx), dy: Int(dy))
            }
        }
    }

    // ---------------- Low-Level Socket Helpers ----------------

    private func sendTcpFrame(_ type: MessageType, _ payload: Data) throws {
        guard connected, let crypto = crypto, tcpFd >= 0 else { return }
        let plain = PacketCodec.encodeFrame(type, payload)
        let encrypted = try crypto.encryptTcp(plain)
        var header = Data(capacity: 4)
        PacketCodec.writeInt32LE(Int32(encrypted.count), to: &header)

        sendLock.lock()
        defer { sendLock.unlock() }
        try writeAll(fd: tcpFd, data: header)
        try writeAll(fd: tcpFd, data: encrypted)
    }

    private func openTcpSocket(host: String, port: UInt16) throws -> Int32 {
        var hints = addrinfo()
        hints.ai_family = AF_INET
        hints.ai_socktype = SOCK_STREAM
        var res: UnsafeMutablePointer<addrinfo>?
        guard getaddrinfo(host, "\(port)", &hints, &res) == 0, let info = res else {
            throw CryptoError.authenticationFailed("Could not resolve host '\(host)'.")
        }
        defer { freeaddrinfo(res) }

        let fd = socket(info.pointee.ai_family, info.pointee.ai_socktype, info.pointee.ai_protocol)
        guard fd >= 0 else { throw CryptoError.authenticationFailed("Could not create TCP socket.") }

        var one: Int32 = 1
        setsockopt(fd, IPPROTO_TCP, TCP_NODELAY, &one, socklen_t(MemoryLayout<Int32>.size))
        setsockopt(fd, SOL_SOCKET, SO_KEEPALIVE, &one, socklen_t(MemoryLayout<Int32>.size))
        setsockopt(fd, SOL_SOCKET, SO_NOSIGPIPE, &one, socklen_t(MemoryLayout<Int32>.size))

        guard Darwin.connect(fd, info.pointee.ai_addr, info.pointee.ai_addrlen) == 0 else {
            close(fd)
            throw CryptoError.authenticationFailed("Could not connect to \(host):\(port).")
        }
        return fd
    }

    private func openUdpSocket() -> (Int32, UInt16) {
        let fd = socket(AF_INET, SOCK_DGRAM, IPPROTO_UDP)
        guard fd >= 0 else { return (-1, 0) }
        var addr = sockaddr_in()
        addr.sin_len = UInt8(MemoryLayout<sockaddr_in>.size)
        addr.sin_family = sa_family_t(AF_INET)
        addr.sin_port = 0
        addr.sin_addr = in_addr(s_addr: INADDR_ANY)
        _ = withUnsafePointer(to: &addr) {
            $0.withMemoryRebound(to: sockaddr.self, capacity: 1) {
                Darwin.bind(fd, $0, socklen_t(MemoryLayout<sockaddr_in>.size))
            }
        }
        var len = socklen_t(MemoryLayout<sockaddr_in>.size)
        _ = withUnsafeMutablePointer(to: &addr) {
            $0.withMemoryRebound(to: sockaddr.self, capacity: 1) {
                getsockname(fd, $0, &len)
            }
        }
        return (fd, UInt16(bigEndian: addr.sin_port))
    }

    private func readExact(fd: Int32, count: Int) throws -> Data {
        var buffer = [UInt8](repeating: 0, count: count)
        var total = 0
        while total < count {
            let n = recv(fd, &buffer[total], count - total, 0)
            if n <= 0 { throw CryptoError.unexpectedEof }
            total += n
        }
        return Data(buffer)
    }

    private func writeAll(fd: Int32, data: Data) throws {
        var sent = 0
        try data.withUnsafeBytes { raw in
            guard let base = raw.baseAddress else { return }
            while sent < data.count {
                let n = send(fd, base.advanced(by: sent), data.count - sent, 0)
                if n <= 0 { throw CryptoError.unexpectedEof }
                sent += n
            }
        }
    }
}
