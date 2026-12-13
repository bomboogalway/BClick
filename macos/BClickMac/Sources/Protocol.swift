import Foundation

enum MessageType: UInt8 {
    case peerInfoUpdate = 1
    case focusEnter = 2
    case focusLeave = 3
    case mouseButton = 4
    case mouseWheel = 5
    case keyEvent = 6
    case mouseMoveTcp = 7

    case clipboardText = 10
    case clipboardImage = 11

    case fileTransferOffer = 20
    case fileTransferChunk = 21
    case fileTransferComplete = 22
    case fileTransferCancel = 23

    case systemCommand = 30

    case heartbeat = 40
    case heartbeatAck = 41

    case mouseMoveUdp = 100
    case udpPing = 101
}

enum ScreenEdge: UInt8 {
    case none = 0
    case left = 1
    case right = 2
    case top = 3
    case bottom = 4

    var opposite: ScreenEdge {
        switch self {
        case .left: return .right
        case .right: return .left
        case .top: return .bottom
        case .bottom: return .top
        case .none: return .none
        }
    }
}

enum MouseButtonKind: UInt8 {
    case left = 1
    case right = 2
    case middle = 3
    case xButton1 = 4
    case xButton2 = 5
}

enum SystemCommandKind: UInt8 {
    case lockWorkStation = 1
    case startScreenSaver = 2
}

struct PacketFrame {
    let type: MessageType
    let payload: Data
}

enum PacketCodec {
    static let maxTcpPayloadBytes = 64 * 1024 * 1024
    static let fileChunkSize = 1024 * 1024
    static let maxFileTransferBytes: Int64 = 5 * 1024 * 1024 * 1024

    static func encodeFrame(_ type: MessageType, _ payload: Data = Data()) -> Data {
        var data = Data(capacity: 1 + payload.count)
        data.append(type.rawValue)
        data.append(payload)
        return data
    }

    static func decodeFrame(_ data: Data) -> PacketFrame? {
        guard let first = data.first, let type = MessageType(rawValue: first) else { return nil }
        let payload = data.count > 1 ? data.subdata(in: 1..<data.count) : Data()
        return PacketFrame(type: type, payload: payload)
    }

    // .NET BinaryWriter 7-bit encoded UTF-8 string compatibility
    static func writeDotNetString(_ str: String, to data: inout Data) {
        let bytes = Data(str.utf8)
        var len = UInt32(bytes.count)
        while len >= 0x80 {
            data.append(UInt8((len & 0x7F) | 0x80))
            len >>= 7
        }
        data.append(UInt8(len))
        data.append(bytes)
    }

    static func readDotNetString(from data: Data, offset: inout Int) -> String? {
        var length = 0
        var shift = 0
        while offset < data.count {
            let b = Int(data[offset])
            offset += 1
            length |= (b & 0x7F) << shift
            if (b & 0x80) == 0 { break }
            shift += 7
            if shift > 28 { return nil }
        }
        guard offset + length <= data.count else { return nil }
        let slice = data.subdata(in: offset..<(offset + length))
        offset += length
        return String(data: slice, encoding: .utf8)
    }

    static func writeInt32LE(_ val: Int32, to data: inout Data) {
        var le = val.littleEndian
        withUnsafeBytes(of: &le) { data.append(contentsOf: $0) }
    }

    static func writeUInt32LE(_ val: UInt32, to data: inout Data) {
        var le = val.littleEndian
        withUnsafeBytes(of: &le) { data.append(contentsOf: $0) }
    }

    static func writeInt64LE(_ val: Int64, to data: inout Data) {
        var le = val.littleEndian
        withUnsafeBytes(of: &le) { data.append(contentsOf: $0) }
    }

    static func readInt32LE(from data: Data, offset: inout Int) -> Int32? {
        guard offset + 4 <= data.count else { return nil }
        let val = data.subdata(in: offset..<(offset + 4)).withUnsafeBytes { $0.load(as: Int32.self) }
        offset += 4
        return Int32(littleEndian: val)
    }

    static func readUInt32LE(from data: Data, offset: inout Int) -> UInt32? {
        guard offset + 4 <= data.count else { return nil }
        let val = data.subdata(in: offset..<(offset + 4)).withUnsafeBytes { $0.load(as: UInt32.self) }
        offset += 4
        return UInt32(littleEndian: val)
    }

    static func readInt64LE(from data: Data, offset: inout Int) -> Int64? {
        guard offset + 8 <= data.count else { return nil }
        let val = data.subdata(in: offset..<(offset + 8)).withUnsafeBytes { $0.load(as: Int64.self) }
        offset += 8
        return Int64(littleEndian: val)
    }

    static func encodePeerInfo(machineName: String, width: Int32, height: Int32, udpPort: Int32, gridX: Int32 = 0, gridY: Int32 = 0) -> Data {
        var d = Data()
        writeDotNetString(machineName, to: &d)
        writeInt32LE(width, to: &d)
        writeInt32LE(height, to: &d)
        writeInt32LE(udpPort, to: &d)
        writeInt32LE(gridX, to: &d)
        writeInt32LE(gridY, to: &d)
        return d
    }

    static func decodePeerInfo(_ data: Data) -> (String, Int32, Int32, Int32, Int32, Int32)? {
        var off = 0
        guard let name = readDotNetString(from: data, offset: &off),
              let w = readInt32LE(from: data, offset: &off),
              let h = readInt32LE(from: data, offset: &off),
              let udp = readInt32LE(from: data, offset: &off),
              let gx = readInt32LE(from: data, offset: &off),
              let gy = readInt32LE(from: data, offset: &off) else { return nil }
        return (name, w, h, udp, gx, gy)
    }

    static func encodeFocusTransition(edge: ScreenEdge, normalized: Double) -> Data {
        var d = Data([edge.rawValue])
        var bits = normalized.bitPattern.littleEndian
        withUnsafeBytes(of: &bits) { d.append(contentsOf: $0) }
        return d
    }

    static func decodeFocusTransition(_ data: Data) -> (ScreenEdge, Double)? {
        guard data.count >= 9, let edge = ScreenEdge(rawValue: data[0]) else { return nil }
        let bits = data.subdata(in: 1..<9).withUnsafeBytes { $0.load(as: UInt64.self) }
        return (edge, Double(bitPattern: UInt64(littleEndian: bits)))
    }

    static func encodeMouseMove(seq: UInt32, dx: Int32, dy: Int32) -> Data {
        var d = Data(capacity: 12)
        writeUInt32LE(seq, to: &d)
        writeInt32LE(dx, to: &d)
        writeInt32LE(dy, to: &d)
        return d
    }

    static func decodeMouseMove(_ data: Data) -> (UInt32, Int32, Int32)? {
        var off = 0
        guard let seq = readUInt32LE(from: data, offset: &off),
              let dx = readInt32LE(from: data, offset: &off),
              let dy = readInt32LE(from: data, offset: &off) else { return nil }
        return (seq, dx, dy)
    }

    static func encodeMouseButton(_ btn: MouseButtonKind, isDown: Bool) -> Data {
        return Data([btn.rawValue, isDown ? 1 : 0])
    }

    static func decodeMouseButton(_ data: Data) -> (MouseButtonKind, Bool)? {
        guard data.count >= 2, let btn = MouseButtonKind(rawValue: data[0]) else { return nil }
        return (btn, data[1] != 0)
    }

    static func encodeMouseWheel(delta: Int32, isHorizontal: Bool) -> Data {
        var d = Data(capacity: 5)
        writeInt32LE(delta, to: &d)
        d.append(isHorizontal ? 1 : 0)
        return d
    }

    static func decodeMouseWheel(_ data: Data) -> (Int32, Bool)? {
        var off = 0
        guard let delta = readInt32LE(from: data, offset: &off), off < data.count else { return nil }
        return (delta, data[off] != 0)
    }

    static func encodeKeyEvent(vk: UInt32, scan: UInt32, isKeyUp: Bool, isExtended: Bool) -> Data {
        var d = Data(capacity: 10)
        writeUInt32LE(vk, to: &d)
        writeUInt32LE(scan, to: &d)
        d.append(isKeyUp ? 1 : 0)
        d.append(isExtended ? 1 : 0)
        return d
    }

    static func decodeKeyEvent(_ data: Data) -> (UInt32, UInt32, Bool, Bool)? {
        var off = 0
        guard let vk = readUInt32LE(from: data, offset: &off),
              let scan = readUInt32LE(from: data, offset: &off),
              off + 2 <= data.count else { return nil }
        return (vk, scan, data[off] != 0, data[off + 1] != 0)
    }

    static func encodeFileOffer(transferId: String, fileName: String, fileSize: Int64) -> Data {
        var d = Data()
        writeDotNetString(transferId, to: &d)
        writeDotNetString(fileName, to: &d)
        writeInt64LE(fileSize, to: &d)
        return d
    }

    static func decodeFileOffer(_ data: Data) -> (String, String, Int64)? {
        var off = 0
        guard let tid = readDotNetString(from: data, offset: &off),
              let name = readDotNetString(from: data, offset: &off),
              let size = readInt64LE(from: data, offset: &off) else { return nil }
        return (tid, name, size)
    }

    static func encodeFileChunk(transferId: String, offset: Int64, chunk: Data) -> Data {
        var d = Data(capacity: transferId.utf8.count + 16 + chunk.count)
        writeDotNetString(transferId, to: &d)
        writeInt64LE(offset, to: &d)
        writeInt32LE(Int32(chunk.count), to: &d)
        d.append(chunk)
        return d
    }

    static func decodeFileChunk(_ data: Data) -> (String, Int64, Data)? {
        var off = 0
        guard let tid = readDotNetString(from: data, offset: &off),
              let fileOffset = readInt64LE(from: data, offset: &off),
              let count = readInt32LE(from: data, offset: &off),
              count >= 0, off + Int(count) <= data.count else { return nil }
        let bytes = data.subdata(in: off..<(off + Int(count)))
        return (tid, fileOffset, bytes)
    }
}
