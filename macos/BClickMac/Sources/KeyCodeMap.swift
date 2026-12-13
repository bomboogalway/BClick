import Foundation
import CoreGraphics

/// Maps Windows Virtual Key codes (VK_*) to macOS CGKeyCode and vice versa
/// so keyboards work seamlessly between Windows and macOS Catalina+.
enum KeyCodeMap {
    private static let vkToMac: [UInt32: CGKeyCode] = [
        // Letters A-Z
        0x41: 0,  0x42: 11, 0x43: 8,  0x44: 2,  0x45: 14, 0x46: 3,  0x47: 5,
        0x48: 4,  0x49: 34, 0x4A: 38, 0x4B: 40, 0x4C: 37, 0x4D: 46, 0x4E: 45,
        0x4F: 31, 0x50: 35, 0x51: 12, 0x52: 15, 0x53: 1,  0x54: 17, 0x55: 32,
        0x56: 9,  0x57: 13, 0x58: 7,  0x59: 16, 0x5A: 6,

        // Digits 0-9
        0x30: 29, 0x31: 18, 0x32: 19, 0x33: 20, 0x34: 21,
        0x35: 23, 0x36: 22, 0x37: 26, 0x38: 28, 0x39: 25,

        // Control & Navigation
        0x08: 51,  // Backspace -> Delete
        0x09: 48,  // Tab
        0x0D: 36,  // Enter -> Return
        0x1B: 53,  // Escape
        0x20: 49,  // Space
        0x21: 116, // PageUp
        0x22: 121, // PageDown
        0x23: 119, // End
        0x24: 115, // Home
        0x25: 123, // Left
        0x26: 126, // Up
        0x27: 124, // Right
        0x28: 125, // Down
        0x2E: 117, // Delete -> Forward Delete

        // Punctuation
        0xBA: 41,  // ;
        0xBB: 24,  // =
        0xBC: 43,  // ,
        0xBD: 27,  // -
        0xBE: 47,  // .
        0xBF: 44,  // /
        0xC0: 50,  // `
        0xDB: 33,  // [
        0xDC: 42,  // \
        0xDD: 30,  // ]
        0xDE: 39,  // '

        // Modifiers
        0x10: 56, 0xA0: 56, 0xA1: 60, // Shift
        0x11: 59, 0xA2: 59, 0xA3: 62, // Control
        0x12: 58, 0xA4: 58, 0xA5: 61, // Alt -> Option
        0x5B: 55, 0x5C: 54,           // Win -> Command
        0x14: 57,                     // CapsLock

        // Function keys F1-F12
        0x70: 122, 0x71: 120, 0x72: 99,  0x73: 118,
        0x74: 96,  0x75: 97,  0x76: 98,  0x77: 100,
        0x78: 101, 0x79: 109, 0x7A: 103, 0x7B: 111
    ]

    private static let macToVk: [CGKeyCode: UInt32] = {
        var inv: [CGKeyCode: UInt32] = [:]
        for (vk, mac) in vkToMac {
            if inv[mac] == nil { inv[mac] = vk }
        }
        return inv
    }()

    static func macKeyCode(forWindowsVK vk: UInt32) -> CGKeyCode? {
        return vkToMac[vk]
    }

    static func windowsVK(forMacKeyCode code: CGKeyCode) -> UInt32? {
        return macToVk[code]
    }
}
