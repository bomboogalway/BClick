import Foundation
import AppKit

// Colors matching the BClick Electric Coral + Deep Charcoal + Warm Off-White palette
extension NSColor {
    static let bclickCharcoal = NSColor(calibratedRed: 0.118, green: 0.125, blue: 0.133, alpha: 1.0) // #1E2022
    static let bclickWarmBg   = NSColor(calibratedRed: 0.898, green: 0.894, blue: 0.867, alpha: 1.0) // #E5E4DD
    static let bclickCoral    = NSColor(calibratedRed: 1.000, green: 0.341, blue: 0.200, alpha: 1.0) // #FF5733
    static let bclickMuted    = NSColor(calibratedRed: 0.541, green: 0.557, blue: 0.576, alpha: 1.0) // #8A8E93
    static let bclickCard     = NSColor.white
}

final class FileDropBoxView: NSView {
    var onFilesDropped: (([URL]) -> Void)?
    private let label = NSTextField(labelWithString: "Drag & drop files here (up to 5 GB) to send to Host")

    override init(frame frameRect: NSRect) {
        super.init(frame: frameRect)
        wantsLayer = true
        layer?.backgroundColor = NSColor(calibratedRed: 0.969, green: 0.969, blue: 0.961, alpha: 1.0).cgColor
        layer?.cornerRadius = 14
        layer?.borderWidth = 1.5
        layer?.borderColor = NSColor.bclickCoral.cgColor

        registerForDraggedTypes([.fileURL])

        label.font = NSFont.systemFont(ofSize: 12, weight: .medium)
        label.textColor = .bclickCharcoal
        label.alignment = .center
        label.translatesAutoresizingMaskIntoConstraints = false
        addSubview(label)
        NSLayoutConstraint.activate([
            label.centerXAnchor.constraint(equalTo: centerXAnchor),
            label.centerYAnchor.constraint(equalTo: centerYAnchor),
            label.leadingAnchor.constraint(greaterThanOrEqualTo: leadingAnchor, constant: 12),
            label.trailingAnchor.constraint(lessThanOrEqualTo: trailingAnchor, constant: -12)
        ])
    }

    required init?(coder: NSCoder) { fatalError() }

    override func draggingEntered(_ sender: NSDraggingInfo) -> NSDragOperation {
        layer?.backgroundColor = NSColor.bclickCoral.withAlphaComponent(0.14).cgColor
        return .copy
    }

    override func draggingExited(_ sender: NSDraggingInfo?) {
        layer?.backgroundColor = NSColor(calibratedRed: 0.969, green: 0.969, blue: 0.961, alpha: 1.0).cgColor
    }

    override func performDragOperation(_ sender: NSDraggingInfo) -> Bool {
        layer?.backgroundColor = NSColor(calibratedRed: 0.969, green: 0.969, blue: 0.961, alpha: 1.0).cgColor
        guard let urls = sender.draggingPasteboard.readObjects(forClasses: [NSURL.self], options: [.urlReadingFileURLsOnly: true]) as? [URL],
              !urls.isEmpty else { return false }
        onFilesDropped?(urls)
        return true
    }
}

final class AppDelegate: NSObject, NSApplicationDelegate {
    private var window: NSWindow!
    private var statusItem: NSStatusItem!

    private let discovery = LanDiscoveryService()
    private let clipboard = MacClipboardService()
    private let fileTransfer = MacFileTransferService()
    private lazy var client = BClickMacClient(clipboard: clipboard, fileTransfer: fileTransfer)

    private var discoveredHosts: [DiscoveredHost] = []

    // UI Controls
    private let hostIpField = NSTextField(string: "")
    private let portField = NSTextField(string: "24800")
    private let pairingField = NSTextField(string: "")
    private let machineNameField = NSTextField(string: Host.current().localizedName ?? "Mac")
    private let discoveredPopup = NSPopUpButton(frame: .zero, pullsDown: false)
    private let connectButton = NSButton(title: "Connect to Host", target: nil, action: nil)
    private let statusLabel = NSTextField(labelWithString: "Ready — Waiting to connect")
    private let axLabel = NSTextField(labelWithString: "")
    private let logTextView = NSTextView()
    private let clipboardToggle = NSButton(checkboxWithTitle: "Clipboard Sharing (Text, Images & Files up to 5 GB)", target: nil, action: nil)

    func applicationDidFinishLaunching(_ notification: Notification) {
        loadPrefs()
        setupStatusBar()
        setupMainWindow()
        wireServices()

        clipboard.start()
        discovery.startClientListener(discoveryPort: 24801)
        refreshAccessibilityLabel()
    }

    func applicationShouldHandleReopen(_ sender: NSApplication, hasVisibleWindows flag: Bool) -> Bool {
        if !flag { window.makeKeyAndOrderFront(nil) }
        return true
    }

    func applicationWillTerminate(_ notification: Notification) {
        savePrefs()
        clipboard.stop()
        discovery.stop()
        client.disconnect()
    }

    private func setupStatusBar() {
        statusItem = NSStatusBar.system.statusItem(withLength: NSStatusItem.squareLength)
        if let btn = statusItem.button {
            btn.title = "BC"
            btn.font = NSFont.systemFont(ofSize: 11, weight: .black)
        }
        let menu = NSMenu()
        menu.addItem(NSMenuItem(title: "Open BClick", action: #selector(showMainWindow), keyEquivalent: "o"))
        menu.addItem(NSMenuItem(title: "Sync Clipboard Now", action: #selector(onSyncClipboard), keyEquivalent: ""))
        menu.addItem(NSMenuItem(title: "Open Transfers Folder", action: #selector(onOpenTransfers), keyEquivalent: ""))
        menu.addItem(NSMenuItem.separator())
        menu.addItem(NSMenuItem(title: "Quit BClick", action: #selector(NSApplication.terminate(_:)), keyEquivalent: "q"))
        statusItem.menu = menu
    }

    private func setupMainWindow() {
        let rect = NSRect(x: 0, y: 0, width: 760, height: 600)
        window = NSWindow(contentRect: rect, styleMask: [.titled, .closable, .miniaturizable], backing: .buffered, defer: false)
        window.title = "BClick for macOS — LAN Mouse, Keyboard & File Sharing"
        window.center()
        window.isReleasedWhenClosed = false
        window.backgroundColor = .bclickWarmBg

        let root = NSView(frame: rect)
        root.wantsLayer = true
        root.layer?.backgroundColor = NSColor.bclickWarmBg.cgColor
        window.contentView = root

        // Top Charcoal Header Bar
        let header = NSView()
        header.wantsLayer = true
        header.layer?.backgroundColor = NSColor.bclickCharcoal.cgColor
        header.translatesAutoresizingMaskIntoConstraints = false
        root.addSubview(header)

        let titleLbl = NSTextField(labelWithString: "BClick  •  macOS Catalina+")
        titleLbl.font = NSFont.systemFont(ofSize: 16, weight: .heavy)
        titleLbl.textColor = .white
        titleLbl.translatesAutoresizingMaskIntoConstraints = false
        header.addSubview(titleLbl)

        let ipBadge = NSTextField(labelWithString: "LAN IP: \(LanDiscoveryService.localLanIPv4())")
        ipBadge.font = NSFont.monospacedSystemFont(ofSize: 11.5, weight: .semibold)
        ipBadge.textColor = .bclickCoral
        ipBadge.translatesAutoresizingMaskIntoConstraints = false
        header.addSubview(ipBadge)

        let aboutBtn = NSButton(title: "About", target: self, action: #selector(onAboutClick))
        aboutBtn.bezelStyle = .rounded
        aboutBtn.translatesAutoresizingMaskIntoConstraints = false
        header.addSubview(aboutBtn)

        // Main White Bento Card
        let card = NSView()
        card.wantsLayer = true
        card.layer?.backgroundColor = NSColor.bclickCard.cgColor
        card.layer?.cornerRadius = 18
        card.translatesAutoresizingMaskIntoConstraints = false
        root.addSubview(card)

        // Accessibility Banner
        axLabel.font = NSFont.systemFont(ofSize: 11.5, weight: .semibold)
        axLabel.translatesAutoresizingMaskIntoConstraints = false
        card.addSubview(axLabel)

        let axBtn = NSButton(title: "Grant Accessibility", target: self, action: #selector(onGrantAccessibility))
        axBtn.bezelStyle = .rounded
        axBtn.translatesAutoresizingMaskIntoConstraints = false
        card.addSubview(axBtn)

        // Discovered Hosts Row
        let discLbl = makeMutedLabel("Auto-Discovered Windows/Mac Hosts on LAN:")
        discoveredPopup.addItem(withTitle: "Searching LAN for BClick Hosts...")
        discoveredPopup.target = self
        discoveredPopup.action = #selector(onHostPicked)
        discoveredPopup.translatesAutoresizingMaskIntoConstraints = false
        card.addSubview(discLbl)
        card.addSubview(discoveredPopup)

        // Host IP, Port, Pairing Code, Machine Name
        let ipLbl = makeMutedLabel("Host LAN IP Address")
        let portLbl = makeMutedLabel("TCP Port")
        let pairLbl = makeMutedLabel("Pairing Code (AES-256-GCM)")
        let nameLbl = makeMutedLabel("This Mac Name")

        hostIpField.placeholderString = "e.g. 192.168.1.50"
        pairingField.placeholderString = "Enter exact Host pairing code"

        for v in [ipLbl, hostIpField, portLbl, portField, pairLbl, pairingField, nameLbl, machineNameField] {
            v.translatesAutoresizingMaskIntoConstraints = false
            card.addSubview(v)
        }

        // Clipboard Toggle + Action Buttons
        clipboardToggle.state = .on
        clipboardToggle.target = self
        clipboardToggle.action = #selector(onToggleClipboard)
        clipboardToggle.translatesAutoresizingMaskIntoConstraints = false
        card.addSubview(clipboardToggle)

        connectButton.bezelStyle = .rounded
        connectButton.target = self
        connectButton.action = #selector(onConnectClick)
        connectButton.translatesAutoresizingMaskIntoConstraints = false
        card.addSubview(connectButton)

        let syncBtn = NSButton(title: "Sync Clipboard", target: self, action: #selector(onSyncClipboard))
        syncBtn.bezelStyle = .rounded
        syncBtn.translatesAutoresizingMaskIntoConstraints = false
        card.addSubview(syncBtn)

        let folderBtn = NSButton(title: "Open Transfers", target: self, action: #selector(onOpenTransfers))
        folderBtn.bezelStyle = .rounded
        folderBtn.translatesAutoresizingMaskIntoConstraints = false
        card.addSubview(folderBtn)

        // Drag & Drop File Zone
        let dropZone = FileDropBoxView()
        dropZone.onFilesDropped = { [weak self] urls in
            self?.client.sendFiles(urls)
        }
        dropZone.translatesAutoresizingMaskIntoConstraints = false
        card.addSubview(dropZone)

        // Activity Log Card
        let logScroll = NSScrollView()
        logScroll.hasVerticalScroller = true
        logScroll.borderType = .noBorder
        logScroll.wantsLayer = true
        logScroll.layer?.cornerRadius = 12
        logScroll.translatesAutoresizingMaskIntoConstraints = false

        logTextView.isEditable = false
        logTextView.font = NSFont.monospacedSystemFont(ofSize: 11, weight: .regular)
        logTextView.backgroundColor = NSColor(calibratedRed: 0.969, green: 0.969, blue: 0.961, alpha: 1.0)
        logTextView.textColor = .bclickCharcoal
        logScroll.documentView = logTextView
        root.addSubview(logScroll)

        // Bottom Status Bar
        let footer = NSView()
        footer.wantsLayer = true
        footer.layer?.backgroundColor = NSColor.bclickCard.cgColor
        footer.layer?.cornerRadius = 14
        footer.translatesAutoresizingMaskIntoConstraints = false
        root.addSubview(footer)

        statusLabel.font = NSFont.systemFont(ofSize: 12, weight: .medium)
        statusLabel.textColor = .bclickCharcoal
        statusLabel.translatesAutoresizingMaskIntoConstraints = false
        footer.addSubview(statusLabel)

        let archBadge = NSTextField(labelWithString: "macOS Catalina+ • AES-256-GCM")
        archBadge.font = NSFont.systemFont(ofSize: 11, weight: .semibold)
        archBadge.textColor = .bclickCoral
        archBadge.translatesAutoresizingMaskIntoConstraints = false
        footer.addSubview(archBadge)

        NSLayoutConstraint.activate([
            header.topAnchor.constraint(equalTo: root.topAnchor),
            header.leadingAnchor.constraint(equalTo: root.leadingAnchor),
            header.trailingAnchor.constraint(equalTo: root.trailingAnchor),
            header.heightAnchor.constraint(equalToConstant: 52),

            titleLbl.leadingAnchor.constraint(equalTo: header.leadingAnchor, constant: 18),
            titleLbl.centerYAnchor.constraint(equalTo: header.centerYAnchor),
            aboutBtn.trailingAnchor.constraint(equalTo: header.trailingAnchor, constant: -16),
            aboutBtn.centerYAnchor.constraint(equalTo: header.centerYAnchor),
            ipBadge.trailingAnchor.constraint(equalTo: aboutBtn.leadingAnchor, constant: -14),
            ipBadge.centerYAnchor.constraint(equalTo: header.centerYAnchor),

            card.topAnchor.constraint(equalTo: header.bottomAnchor, constant: 14),
            card.leadingAnchor.constraint(equalTo: root.leadingAnchor, constant: 16),
            card.trailingAnchor.constraint(equalTo: root.trailingAnchor, constant: -16),
            card.heightAnchor.constraint(equalToConstant: 332),

            axLabel.topAnchor.constraint(equalTo: card.topAnchor, constant: 14),
            axLabel.leadingAnchor.constraint(equalTo: card.leadingAnchor, constant: 18),
            axBtn.trailingAnchor.constraint(equalTo: card.trailingAnchor, constant: -18),
            axBtn.centerYAnchor.constraint(equalTo: axLabel.centerYAnchor),

            discLbl.topAnchor.constraint(equalTo: axLabel.bottomAnchor, constant: 14),
            discLbl.leadingAnchor.constraint(equalTo: card.leadingAnchor, constant: 18),
            discoveredPopup.topAnchor.constraint(equalTo: discLbl.bottomAnchor, constant: 4),
            discoveredPopup.leadingAnchor.constraint(equalTo: card.leadingAnchor, constant: 18),
            discoveredPopup.trailingAnchor.constraint(equalTo: card.trailingAnchor, constant: -18),

            ipLbl.topAnchor.constraint(equalTo: discoveredPopup.bottomAnchor, constant: 12),
            ipLbl.leadingAnchor.constraint(equalTo: card.leadingAnchor, constant: 18),
            hostIpField.topAnchor.constraint(equalTo: ipLbl.bottomAnchor, constant: 4),
            hostIpField.leadingAnchor.constraint(equalTo: card.leadingAnchor, constant: 18),
            hostIpField.widthAnchor.constraint(equalToConstant: 240),

            portLbl.topAnchor.constraint(equalTo: ipLbl.topAnchor),
            portLbl.leadingAnchor.constraint(equalTo: hostIpField.trailingAnchor, constant: 12),
            portField.topAnchor.constraint(equalTo: hostIpField.topAnchor),
            portField.leadingAnchor.constraint(equalTo: portLbl.leadingAnchor),
            portField.widthAnchor.constraint(equalToConstant: 90),

            nameLbl.topAnchor.constraint(equalTo: ipLbl.topAnchor),
            nameLbl.leadingAnchor.constraint(equalTo: portField.trailingAnchor, constant: 12),
            machineNameField.topAnchor.constraint(equalTo: hostIpField.topAnchor),
            machineNameField.leadingAnchor.constraint(equalTo: nameLbl.leadingAnchor),
            machineNameField.trailingAnchor.constraint(equalTo: card.trailingAnchor, constant: -18),

            pairLbl.topAnchor.constraint(equalTo: hostIpField.bottomAnchor, constant: 12),
            pairLbl.leadingAnchor.constraint(equalTo: card.leadingAnchor, constant: 18),
            pairingField.topAnchor.constraint(equalTo: pairLbl.bottomAnchor, constant: 4),
            pairingField.leadingAnchor.constraint(equalTo: card.leadingAnchor, constant: 18),
            pairingField.widthAnchor.constraint(equalToConstant: 240),

            connectButton.centerYAnchor.constraint(equalTo: pairingField.centerYAnchor),
            connectButton.leadingAnchor.constraint(equalTo: pairingField.trailingAnchor, constant: 12),
            syncBtn.centerYAnchor.constraint(equalTo: pairingField.centerYAnchor),
            syncBtn.leadingAnchor.constraint(equalTo: connectButton.trailingAnchor, constant: 8),
            folderBtn.centerYAnchor.constraint(equalTo: pairingField.centerYAnchor),
            folderBtn.leadingAnchor.constraint(equalTo: syncBtn.trailingAnchor, constant: 8),

            clipboardToggle.topAnchor.constraint(equalTo: pairingField.bottomAnchor, constant: 12),
            clipboardToggle.leadingAnchor.constraint(equalTo: card.leadingAnchor, constant: 18),

            dropZone.topAnchor.constraint(equalTo: clipboardToggle.bottomAnchor, constant: 12),
            dropZone.leadingAnchor.constraint(equalTo: card.leadingAnchor, constant: 18),
            dropZone.trailingAnchor.constraint(equalTo: card.trailingAnchor, constant: -18),
            dropZone.heightAnchor.constraint(equalToConstant: 56),

            logScroll.topAnchor.constraint(equalTo: card.bottomAnchor, constant: 12),
            logScroll.leadingAnchor.constraint(equalTo: root.leadingAnchor, constant: 16),
            logScroll.trailingAnchor.constraint(equalTo: root.trailingAnchor, constant: -16),
            logScroll.bottomAnchor.constraint(equalTo: footer.topAnchor, constant: -12),

            footer.leadingAnchor.constraint(equalTo: root.leadingAnchor, constant: 16),
            footer.trailingAnchor.constraint(equalTo: root.trailingAnchor, constant: -16),
            footer.bottomAnchor.constraint(equalTo: root.bottomAnchor, constant: -12),
            footer.heightAnchor.constraint(equalToConstant: 36),

            statusLabel.leadingAnchor.constraint(equalTo: footer.leadingAnchor, constant: 14),
            statusLabel.centerYAnchor.constraint(equalTo: footer.centerYAnchor),
            archBadge.trailingAnchor.constraint(equalTo: footer.trailingAnchor, constant: -14),
            archBadge.centerYAnchor.constraint(equalTo: footer.centerYAnchor)
        ])

        window.makeKeyAndOrderFront(nil)
        NSApp.activate(ignoringOtherApps: true)
    }

    private func makeMutedLabel(_ text: String) -> NSTextField {
        let lbl = NSTextField(labelWithString: text)
        lbl.font = NSFont.systemFont(ofSize: 11, weight: .regular)
        lbl.textColor = .bclickMuted
        return lbl
    }

    private func wireServices() {
        discovery.onHostsUpdated = { [weak self] hosts in
            guard let self = self else { return }
            self.discoveredHosts = hosts
            self.discoveredPopup.removeAllItems()
            if hosts.isEmpty {
                self.discoveredPopup.addItem(withTitle: "Searching LAN for BClick Hosts...")
            } else {
                for h in hosts { self.discoveredPopup.addItem(withTitle: h.displayText) }
                if self.hostIpField.stringValue.isEmpty, let first = hosts.first {
                    self.hostIpField.stringValue = first.ipAddress
                    self.portField.stringValue = "\(first.tcpPort)"
                }
            }
        }

        clipboard.onLocalTextCopied = { [weak self] text in self?.client.sendClipboardText(text) }
        clipboard.onLocalImageCopied = { [weak self] png in self?.client.sendClipboardImage(png) }
        clipboard.onLocalFilesCopied = { [weak self] urls in self?.client.sendFiles(urls) }
        clipboard.onLog = { [weak self] msg in self?.appendLog(msg) }

        fileTransfer.onLog = { [weak self] msg in self?.appendLog(msg) }
        fileTransfer.onFileReceived = { [weak self] url in
            self?.clipboard.placeReceivedFileOnPasteboard(url)
            self?.appendLog("Ready to paste (Cmd+V): \(url.lastPathComponent)")
        }

        client.onLog = { [weak self] msg in self?.appendLog(msg) }
        client.onStatusChanged = { [weak self] text, isConnected in
            guard let self = self else { return }
            self.statusLabel.stringValue = text
            self.connectButton.title = isConnected ? "Disconnect" : "Connect to Host"
        }
    }

    private func refreshAccessibilityLabel() {
        let trusted = MacInputEngine.isAccessibilityTrusted(prompt: false)
        if trusted {
            axLabel.stringValue = "✓ Accessibility Permission Granted (Mouse & Keyboard Ready)"
            axLabel.textColor = NSColor(calibratedRed: 0.086, green: 0.639, blue: 0.290, alpha: 1.0)
        } else {
            axLabel.stringValue = "⚠ Accessibility Permission Required to Control This Mac"
            axLabel.textColor = .bclickCoral
        }
    }

    @objc private func showMainWindow() {
        window.makeKeyAndOrderFront(nil)
        NSApp.activate(ignoringOtherApps: true)
    }

    @objc private func onGrantAccessibility() {
        _ = MacInputEngine.isAccessibilityTrusted(prompt: true)
        MacInputEngine.openAccessibilitySettings()
        DispatchQueue.main.asyncAfter(deadline: .now() + 2.0) { self.refreshAccessibilityLabel() }
    }

    @objc private func onHostPicked() {
        let idx = discoveredPopup.indexOfSelectedItem
        guard idx >= 0 && idx < discoveredHosts.count else { return }
        let h = discoveredHosts[idx]
        hostIpField.stringValue = h.ipAddress
        portField.stringValue = "\(h.tcpPort)"
    }

    @objc private func onConnectClick() {
        savePrefs()
        if client.isConnected {
            client.disconnect()
            return
        }
        let host = hostIpField.stringValue.trimmingCharacters(in: .whitespacesAndNewlines)
        let code = pairingField.stringValue.trimmingCharacters(in: .whitespacesAndNewlines)
        let port = UInt16(portField.stringValue) ?? 24800
        let name = machineNameField.stringValue.isEmpty ? "Mac" : machineNameField.stringValue

        guard !host.isEmpty else {
            appendLog("Enter a Host LAN IP address or select a discovered Host first.")
            return
        }
        guard !code.isEmpty else {
            appendLog("Enter the exact Pairing Code shown on the Host PC.")
            return
        }

        refreshAccessibilityLabel()
        client.connect(host: host, port: port, pairingCode: code, machineName: name)
    }

    @objc private func onToggleClipboard() {
        clipboard.isEnabled = (clipboardToggle.state == .on)
    }

    @objc private func onSyncClipboard() {
        clipboard.forceSyncNow()
    }

    @objc private func onOpenTransfers() {
        try? FileManager.default.createDirectory(at: fileTransfer.transfersDirectory, withIntermediateDirectories: true)
        NSWorkspace.shared.open(fileTransfer.transfersDirectory)
    }

    @objc private func onAboutClick() {
        let alert = NSAlert()
        alert.messageText = "BClick v2.5.1 for macOS"
        alert.informativeText = """
        Developed by Bomboo Galway
        Builder of sharp tools for borderless workflows. Turning everyday friction into fast, clean, and effortless digital experiences — engineered with craft for people creating anywhere in the world.

        Email: bomboogalway@gmail.com
        Website: https://bomboogalway.com

        Disclaimer: Provided "as is" for trusted private LAN use only. All local traffic is encrypted end-to-end with AES-256-GCM.
        """
        alert.addButton(withTitle: "OK")
        alert.addButton(withTitle: "Visit Website")
        if alert.runModal() == .alertSecondButtonReturn, let url = URL(string: "https://bomboogalway.com") {
            NSWorkspace.shared.open(url)
        }
    }

    private func appendLog(_ message: String) {
        DispatchQueue.main.async {
            let df = DateFormatter()
            df.dateFormat = "HH:mm:ss"
            let line = "[\(df.string(from: Date()))] \(message)\n"
            self.logTextView.string += line
            self.logTextView.scrollToEndOfDocument(nil)
        }
    }

    private func loadPrefs() {
        let d = UserDefaults.standard
        if let ip = d.string(forKey: "HostIp") { hostIpField.stringValue = ip }
        if let port = d.string(forKey: "TcpPort"), !port.isEmpty { portField.stringValue = port }
        if let code = d.string(forKey: "PairingCode") { pairingField.stringValue = code }
        if let name = d.string(forKey: "MachineName"), !name.isEmpty { machineNameField.stringValue = name }
    }

    private func savePrefs() {
        let d = UserDefaults.standard
        d.set(hostIpField.stringValue, forKey: "HostIp")
        d.set(portField.stringValue, forKey: "TcpPort")
        d.set(pairingField.stringValue, forKey: "PairingCode")
        d.set(machineNameField.stringValue, forKey: "MachineName")
    }
}

@main
struct BClickEntry {
    static func main() {
        let app = NSApplication.shared
        app.setActivationPolicy(.regular)
        let delegate = AppDelegate()
        app.delegate = delegate
        app.run()
    }
}
