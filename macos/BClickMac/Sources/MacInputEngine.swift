import Foundation
import AppKit
import CoreGraphics
import ApplicationServices

/// Handles native macOS input injection (Client mode via CGEvent) and Accessibility permission checks.
/// Compatible with macOS 10.15 Catalina and newer.
final class MacInputEngine {
    private var currentFlags: CGEventFlags = []
    private var leftButtonDown = false
    private var rightButtonDown = false

    static func isAccessibilityTrusted(prompt: Bool = false) -> Bool {
        let key = kAXTrustedCheckOptionPrompt.takeUnretainedValue() as String
        let options = [key: prompt] as CFDictionary
        return AXIsProcessTrustedWithOptions(options)
    }

    static func openAccessibilitySettings() {
        if let url = URL(string: "x-apple.systempreferences:com.apple.preference.security?Privacy_Accessibility") {
            NSWorkspace.shared.open(url)
        }
    }

    static func mainScreenBounds() -> CGRect {
        let mainId = CGMainDisplayID()
        return CGDisplayBounds(mainId)
    }

    func moveMouse(to point: CGPoint) {
        let eventType: CGEventType
        let button: CGMouseButton
        if leftButtonDown {
            eventType = .leftMouseDragged
            button = .left
        } else if rightButtonDown {
            eventType = .rightMouseDragged
            button = .right
        } else {
            eventType = .mouseMoved
            button = .left
        }

        CGWarpMouseCursorPosition(point)
        if let ev = CGEvent(mouseEventSource: nil, mouseType: eventType, mouseCursorPosition: point, mouseButton: button) {
            ev.flags = currentFlags
            ev.post(tap: .cghidEventTap)
        }
    }

    func injectMouseButton(_ kind: MouseButtonKind, isDown: Bool, at point: CGPoint) {
        let type: CGEventType
        let btn: CGMouseButton

        switch kind {
        case .left:
            leftButtonDown = isDown
            type = isDown ? .leftMouseDown : .leftMouseUp
            btn = .left
        case .right:
            rightButtonDown = isDown
            type = isDown ? .rightMouseDown : .rightMouseUp
            btn = .right
        case .middle:
            type = isDown ? .otherMouseDown : .otherMouseUp
            btn = .center
        case .xButton1, .xButton2:
            type = isDown ? .otherMouseDown : .otherMouseUp
            btn = .center
        }

        if let ev = CGEvent(mouseEventSource: nil, mouseType: type, mouseCursorPosition: point, mouseButton: btn) {
            ev.flags = currentFlags
            ev.post(tap: .cghidEventTap)
        }
    }

    func injectMouseWheel(delta: Int32, isHorizontal: Bool) {
        // Windows sends multiples of 120 per wheel notch; scale smoothly to macOS scroll lines
        let lines = Int32(round(Double(delta) / 40.0))
        if isHorizontal {
            if let ev = CGEvent(scrollWheelEvent2Source: nil, units: .line, wheelCount: 2, wheel1: 0, wheel2: lines, wheel3: 0) {
                ev.post(tap: .cghidEventTap)
            }
        } else {
            if let ev = CGEvent(scrollWheelEvent2Source: nil, units: .line, wheelCount: 1, wheel1: lines, wheel2: 0, wheel3: 0) {
                ev.post(tap: .cghidEventTap)
            }
        }
    }

    func injectKey(windowsVK: UInt32, isKeyUp: Bool) {
        updateModifierFlags(vk: windowsVK, isKeyUp: isKeyUp)

        guard let keyCode = KeyCodeMap.macKeyCode(forWindowsVK: windowsVK) else { return }
        if let ev = CGEvent(keyboardEventSource: nil, virtualKey: keyCode, keyDown: !isKeyUp) {
            ev.flags = currentFlags
            ev.post(tap: .cghidEventTap)
        }
    }

    func releaseAllModifiers() {
        currentFlags = []
        leftButtonDown = false
        rightButtonDown = false
    }

    private func updateModifierFlags(vk: UInt32, isKeyUp: Bool) {
        let flag: CGEventFlags?
        switch vk {
        case 0x10, 0xA0, 0xA1: flag = .maskShift
        case 0x11, 0xA2, 0xA3: flag = .maskControl
        case 0x12, 0xA4, 0xA5: flag = .maskAlternate
        case 0x5B, 0x5C:       flag = .maskCommand
        default:               flag = nil
        }
        guard let f = flag else { return }
        if isKeyUp { currentFlags.remove(f) } else { currentFlags.insert(f) }
    }

    static func lockScreen() {
        let task = Process()
        task.launchPath = "/System/Library/CoreServices/Menu Extras/User.menu/Contents/Resources/CGSession"
        task.arguments = ["-suspend"]
        try? task.run()
    }

    static func startScreenSaver() {
        let task = Process()
        task.launchPath = "/usr/bin/open"
        task.arguments = ["-a", "ScreenSaverEngine"]
        try? task.run()
    }
}
