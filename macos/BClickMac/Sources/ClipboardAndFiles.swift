import Foundation
import AppKit
import CryptoKit

/// Monitors macOS NSPasteboard for text, PNG images, and copied files (up to 5 GB)
/// and syncs them with connected BClick Windows/Mac peers without echo loops.
final class MacClipboardService {
    private var timer: Timer?
    private var lastChangeCount: Int = NSPasteboard.general.changeCount
    private var lastHash: String = ""
    private var suppressUntil: Date = .distantPast

    var isEnabled = true
    var onLocalTextCopied: ((String) -> Void)?
    var onLocalImageCopied: ((Data) -> Void)?
    var onLocalFilesCopied: (([URL]) -> Void)?
    var onLog: ((String) -> Void)?

    func start() {
        stop()
        lastChangeCount = NSPasteboard.general.changeCount
        timer = Timer.scheduledTimer(withTimeInterval: 0.3, repeats: true) { [weak self] _ in
            self?.checkPasteboard(force: false)
        }
    }

    func stop() {
        timer?.invalidate()
        timer = nil
    }

    func forceSyncNow() {
        checkPasteboard(force: true)
    }

    private func checkPasteboard(force: Bool) {
        guard isEnabled else { return }
        let pb = NSPasteboard.general
        if !force {
            guard pb.changeCount != lastChangeCount else { return }
            lastChangeCount = pb.changeCount
            guard Date() >= suppressUntil else { return }
        }

        // 1. Copied files (Cmd+C in Finder)
        if let urls = pb.readObjects(forClasses: [NSURL.self], options: [.urlReadingFileURLsOnly: true]) as? [URL], !urls.isEmpty {
            let validFiles = urls.filter { url in
                var isDir: ObjCBool = false
                return FileManager.default.fileExists(atPath: url.path, isDirectory: &isDir) && !isDir.boolValue
            }
            if !validFiles.isEmpty {
                let key = "F:" + validFiles.map { $0.path }.joined(separator: "|")
                let h = sha256Hex(Data(key.utf8))
                if force || h != lastHash {
                    lastHash = h
                    onLocalFilesCopied?(validFiles)
                    onLog?("Clipboard file(s) queued for LAN transfer (\(validFiles.count)).")
                    return
                }
            }
        }

        // 2. Copied text
        if let text = pb.string(forType: .string), !text.isEmpty {
            let h = sha256Hex(Data(("T:" + text).utf8))
            if force || h != lastHash {
                lastHash = h
                onLocalTextCopied?(text)
                onLog?("Clipboard text synced (\(text.count) chars).")
                return
            }
        }

        // 3. Copied image -> PNG
        if let img = NSImage(pasteboard: pb), let tiff = img.tiffRepresentation,
           let rep = NSBitmapImageRep(data: tiff), let png = rep.representation(using: .png, properties: [:]) {
            let h = sha256Hex(png)
            if force || h != lastHash {
                lastHash = h
                onLocalImageCopied?(png)
                onLog?("Clipboard image synced (\(png.count / 1024) KB PNG).")
            }
        }
    }

    func applyRemoteText(_ text: String) {
        guard isEnabled else { return }
        let h = sha256Hex(Data(("T:" + text).utf8))
        guard h != lastHash else { return }
        DispatchQueue.main.async {
            self.lastHash = h
            self.suppressUntil = Date().addingTimeInterval(0.6)
            let pb = NSPasteboard.general
            pb.clearContents()
            pb.setString(text, forType: .string)
            self.lastChangeCount = pb.changeCount
            self.onLog?("Received clipboard text (\(text.count) chars) — press Cmd+V.")
        }
    }

    func applyRemoteImage(_ png: Data) {
        guard isEnabled, !png.isEmpty else { return }
        let h = sha256Hex(png)
        guard h != lastHash else { return }
        DispatchQueue.main.async {
            guard let img = NSImage(data: png) else { return }
            self.lastHash = h
            self.suppressUntil = Date().addingTimeInterval(0.6)
            let pb = NSPasteboard.general
            pb.clearContents()
            pb.writeObjects([img])
            self.lastChangeCount = pb.changeCount
            self.onLog?("Received clipboard image (\(png.count / 1024) KB) — press Cmd+V.")
        }
    }

    func placeReceivedFileOnPasteboard(_ url: URL) {
        DispatchQueue.main.async {
            self.lastHash = self.sha256Hex(Data(("F:" + url.path).utf8))
            self.suppressUntil = Date().addingTimeInterval(0.6)
            let pb = NSPasteboard.general
            pb.clearContents()
            pb.writeObjects([url as NSURL])
            self.lastChangeCount = pb.changeCount
        }
    }

    private func sha256Hex(_ data: Data) -> String {
        SHA256.hash(data: data).map { String(format: "%02x", $0) }.joined()
    }
}

/// Manages 1 MB chunked file transfers up to 5 GB into ~/Downloads/BClick Transfers.
final class MacFileTransferService {
    private final class Inbound {
        let fileName: String
        let totalBytes: Int64
        var receivedBytes: Int64 = 0
        let tempUrl: URL
        let finalUrl: URL
        let handle: FileHandle
        init(fileName: String, totalBytes: Int64, tempUrl: URL, finalUrl: URL, handle: FileHandle) {
            self.fileName = fileName
            self.totalBytes = totalBytes
            self.tempUrl = tempUrl
            self.finalUrl = finalUrl
            self.handle = handle
        }
    }

    private var inbound: [String: Inbound] = [:]
    private let lock = NSLock()

    let transfersDirectory: URL = {
        let dl = FileManager.default.urls(for: .downloadsDirectory, in: .userDomainMask).first
            ?? URL(fileURLWithPath: NSHomeDirectory()).appendingPathComponent("Downloads")
        return dl.appendingPathComponent("BClick Transfers", isDirectory: true)
    }()

    var onLog: ((String) -> Void)?
    var onFileReceived: ((URL) -> Void)?

    func handleOffer(_ payload: Data) {
        guard let (tid, rawName, fileSize) = PacketCodec.decodeFileOffer(payload) else { return }
        guard fileSize >= 0 && fileSize <= PacketCodec.maxFileTransferBytes else {
            onLog?("Rejected '\(rawName)': exceeds 5 GB limit.")
            return
        }

        let safeName = (rawName as NSString).lastPathComponent
        try? FileManager.default.createDirectory(at: transfersDirectory, withIntermediateDirectories: true)
        let finalUrl = uniqueUrl(for: transfersDirectory.appendingPathComponent(safeName.isEmpty ? "file" : safeName))
        let tempUrl = finalUrl.appendingPathExtension("bclickpart")
        FileManager.default.createFile(atPath: tempUrl.path, contents: nil)

        guard let handle = try? FileHandle(forWritingTo: tempUrl) else { return }
        lock.lock()
        inbound[tid] = Inbound(fileName: finalUrl.lastPathComponent, totalBytes: fileSize, tempUrl: tempUrl, finalUrl: finalUrl, handle: handle)
        lock.unlock()
        onLog?("Receiving '\(finalUrl.lastPathComponent)' (\(formatBytes(fileSize)))...")
    }

    func handleChunk(_ payload: Data) {
        guard let (tid, offset, bytes) = PacketCodec.decodeFileChunk(payload) else { return }
        lock.lock()
        guard let tx = inbound[tid] else { lock.unlock(); return }
        tx.handle.seek(toFileOffset: UInt64(offset))
        tx.handle.write(bytes)
        tx.receivedBytes += Int64(bytes.count)
        lock.unlock()
    }

    func handleComplete(_ payload: Data) {
        guard let tid = String(data: payload, encoding: .utf8) else { return }
        lock.lock()
        guard let tx = inbound.removeValue(forKey: tid) else { lock.unlock(); return }
        lock.unlock()

        tx.handle.synchronizeFile()
        tx.handle.closeFile()
        try? FileManager.default.moveItem(at: tx.tempUrl, to: tx.finalUrl)
        onLog?("Saved '\(tx.fileName)' -> ~/Downloads/BClick Transfers/")
        onFileReceived?(tx.finalUrl)
    }

    func handleCancel(_ payload: Data) {
        guard let tid = String(data: payload, encoding: .utf8) else { return }
        lock.lock()
        if let tx = inbound.removeValue(forKey: tid) {
            tx.handle.closeFile()
            try? FileManager.default.removeItem(at: tx.tempUrl)
            onLog?("Cancelled transfer '\(tx.fileName)'.")
        }
        lock.unlock()
    }

    private func uniqueUrl(for url: URL) -> URL {
        if !FileManager.default.fileExists(atPath: url.path) { return url }
        let dir = url.deletingLastPathComponent()
        let stem = url.deletingPathExtension().lastPathComponent
        let ext = url.pathExtension
        for i in 1..<9999 {
            let name = ext.isEmpty ? "\(stem) (\(i))" : "\(stem) (\(i)).\(ext)"
            let candidate = dir.appendingPathComponent(name)
            if !FileManager.default.fileExists(atPath: candidate.path) { return candidate }
        }
        return dir.appendingPathComponent(UUID().uuidString)
    }

    func formatBytes(_ bytes: Int64) -> String {
        let d = Double(bytes)
        if bytes < 1024 { return "\(bytes) B" }
        if bytes < 1024 * 1024 { return String(format: "%.1f KB", d / 1024.0) }
        if bytes < 1024 * 1024 * 1024 { return String(format: "%.1f MB", d / (1024.0 * 1024.0)) }
        return String(format: "%.2f GB", d / (1024.0 * 1024.0 * 1024.0))
    }
}
