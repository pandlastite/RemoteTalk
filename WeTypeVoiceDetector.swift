import AppKit
import CoreGraphics
import Foundation

struct WeTypeVoiceConfiguration: Equatable {
    enum Mode: Equatable {
        case pushToTalk
        case toggle
        case disabled
        case unknown

        var title: String {
            switch self {
            case .pushToTalk: return "按住说话"
            case .toggle: return "切换语音输入"
            case .disabled: return "未启用"
            case .unknown: return "未识别"
            }
        }
    }

    let shortcut: Hotkey?
    let mode: Mode
    let message: String
}

final class WeTypeVoiceDetector {
    private let settingsURL: URL

    init(settingsURL: URL? = nil) {
        self.settingsURL = settingsURL ?? FileManager.default.homeDirectoryForCurrentUser
            .appendingPathComponent("Library/Application Support/WeType/mmkv/wetype.settings")
    }

    func detect() -> WeTypeVoiceConfiguration {
        guard let data = try? Data(contentsOf: settingsURL) else {
            return WeTypeVoiceConfiguration(
                shortcut: nil,
                mode: .unknown,
                message: "未找到微信输入法设置，请确认已安装并打开过微信输入法。"
            )
        }
        guard let values = parseVoiceSettings(data) else {
            return WeTypeVoiceConfiguration(
                shortcut: nil,
                mode: .unknown,
                message: "微信输入法设置暂时无法读取，请稍后点击“刷新识别”。"
            )
        }

        if values["voiceRecorderShortcut_enabled"]?.boolean == false {
            return WeTypeVoiceConfiguration(
                shortcut: nil,
                mode: .disabled,
                message: "微信输入法未启用语音输入快捷键。"
            )
        }

        let pushToTalkEnabled = values["voicePTTHotKey"]?.boolean == true
        let toggleEnabled = values["voiceToggleHotKey"]?.boolean == true
        let mode: WeTypeVoiceConfiguration.Mode
        let keyCodesKey: String
        let modifiersKey: String

        if pushToTalkEnabled && !toggleEnabled {
            mode = .pushToTalk
            keyCodesKey = "voicePTTShortcut_keyCodes"
            modifiersKey = "voicePTTShortcut_modifiers"
        } else if toggleEnabled && !pushToTalkEnabled {
            mode = .toggle
            keyCodesKey = "voiceToggleShortcut_keyCodes"
            modifiersKey = "voiceToggleShortcut_modifiers"
        } else if !pushToTalkEnabled && !toggleEnabled {
            return WeTypeVoiceConfiguration(
                shortcut: nil,
                mode: .disabled,
                message: "微信输入法未启用语音输入快捷键。"
            )
        } else {
            return WeTypeVoiceConfiguration(
                shortcut: nil,
                mode: .unknown,
                message: "微信输入法同时启用了两种语音方式，暂不能确定当前方式。"
            )
        }

        guard let keyCodesText = values[keyCodesKey]?.string,
              let keyCodes = Self.parseKeyCodes(keyCodesText),
              let shortcut = Self.shortcut(
                  keyCodes: keyCodes,
                  modifiers: values[modifiersKey]
              ) else {
            return WeTypeVoiceConfiguration(
                shortcut: nil,
                mode: mode,
                message: "已识别为“\(mode.title)”，但快捷键格式暂不支持。"
            )
        }

        return WeTypeVoiceConfiguration(
            shortcut: shortcut,
            mode: mode,
            message: "已从本机微信输入法设置读取。"
        )
    }

    private func parseVoiceSettings(_ data: Data) -> [String: StoredValue]? {
        let bytes = Array(data)
        guard bytes.count >= 8 else { return nil }

        let payloadLength = UInt32(bytes[0])
            | UInt32(bytes[1]) << 8
            | UInt32(bytes[2]) << 16
            | UInt32(bytes[3]) << 24
        guard payloadLength >= 4, payloadLength <= UInt32(bytes.count - 4) else { return nil }

        let endOffset = 4 + Int(payloadLength)
        var reader = MMKVReader(bytes: Array(bytes.prefix(endOffset)), offset: 8)
        var values: [String: StoredValue] = [:]
        var recordCount = 0

        while reader.offset < endOffset {
            guard let keyLength = reader.readVarInt() else { return nil }
            if keyLength == 0 { break }
            guard keyLength <= 1024,
                  let keyData = reader.read(count: Int(keyLength)),
                  let key = String(data: keyData, encoding: .utf8),
                  let valueLength = reader.readVarInt(),
                  let valueData = reader.read(count: Int(valueLength)) else {
                return nil
            }
            recordCount += 1

            if Self.trackedKeys.contains(key) {
                values[key] = .raw(valueData)
            }
        }

        guard recordCount > 0 else { return nil }
        return values
    }

    private static let trackedKeys: Set<String> = [
        "voicePTTHotKey",
        "voicePTTShortcut_keyCodes",
        "voicePTTShortcut_modifiers",
        "voicePTTShortcut_tapCount",
        "voiceToggleHotKey",
        "voiceToggleShortcut_keyCodes",
        "voiceToggleShortcut_modifiers",
        "voiceToggleShortcut_tapCount",
        "voiceRecorderShortcut_enabled",
    ]

    private static func parseKeyCodes(_ text: String) -> [Int]? {
        guard text.hasPrefix("["), text.hasSuffix("]") else { return nil }
        let contents = text.dropFirst().dropLast()
        let parts = contents.split(whereSeparator: { $0 == "," || $0.isWhitespace })
        guard !parts.isEmpty else { return nil }
        let keyCodes = parts.compactMap { Int($0) }
        guard keyCodes.count == parts.count,
              keyCodes.allSatisfy({ $0 >= 0 && $0 <= 127 }) else {
            return nil
        }
        return keyCodes
    }

    private static func shortcut(keyCodes: [Int], modifiers: StoredValue?) -> Hotkey? {
        var flags: UInt64 = 0
        var primaryKeyCode: Int64?

        for keyCode in keyCodes {
            switch keyCode {
            case 54: flags |= CGEventFlags.maskCommand.rawValue | 0x10
            case 55: flags |= CGEventFlags.maskCommand.rawValue | 0x8
            case 56: flags |= CGEventFlags.maskShift.rawValue | 0x2
            case 60: flags |= CGEventFlags.maskShift.rawValue | 0x4
            case 57: flags |= CGEventFlags.maskAlphaShift.rawValue
            case 58: flags |= CGEventFlags.maskAlternate.rawValue | 0x20
            case 61: flags |= CGEventFlags.maskAlternate.rawValue | 0x40
            case 59: flags |= CGEventFlags.maskControl.rawValue | 0x1
            case 62: flags |= CGEventFlags.maskControl.rawValue | 0x2000
            case 63: flags |= CGEventFlags.maskSecondaryFn.rawValue
            default:
                guard primaryKeyCode == nil else { return nil }
                primaryKeyCode = Int64(keyCode)
            }
        }

        if let rawValue = modifiers?.integer {
            let modifierFlags = NSEvent.ModifierFlags(rawValue: UInt(truncatingIfNeeded: rawValue))
            if modifierFlags.contains(.control) { flags |= CGEventFlags.maskControl.rawValue }
            if modifierFlags.contains(.option) { flags |= CGEventFlags.maskAlternate.rawValue }
            if modifierFlags.contains(.command) { flags |= CGEventFlags.maskCommand.rawValue }
            if modifierFlags.contains(.shift) { flags |= CGEventFlags.maskShift.rawValue }
            if modifierFlags.contains(.capsLock) { flags |= CGEventFlags.maskAlphaShift.rawValue }
            if modifierFlags.contains(.function) { flags |= CGEventFlags.maskSecondaryFn.rawValue }
        }

        if let primaryKeyCode {
            return Hotkey(keyCode: primaryKeyCode, flags: flags)
        }
        guard let modifierKeyCode = keyCodes.last else { return nil }
        return Hotkey(keyCode: Int64(modifierKeyCode), flags: flags)
    }
}

private struct MMKVReader {
    let bytes: [UInt8]
    var offset: Int

    mutating func readVarInt() -> UInt64? {
        var value: UInt64 = 0
        var shift = 0

        while offset < bytes.count && shift < 70 {
            let byte = bytes[offset]
            offset += 1
            value |= UInt64(byte & 0x7f) << shift
            if byte & 0x80 == 0 { return value }
            shift += 7
        }
        return nil
    }

    mutating func read(count: Int) -> Data? {
        guard count >= 0, count <= bytes.count - offset else { return nil }
        let end = offset + count
        let data = Data(bytes[offset..<end])
        offset = end
        return data
    }
}

private enum StoredValue {
    case raw(Data)

    var boolean: Bool? {
        guard case let .raw(data) = self, data.count == 1 else { return nil }
        guard let byte = data.first, byte <= 0x01 else { return nil }
        return byte == 0x01
    }

    var integer: Int64? {
        guard case let .raw(data) = self else { return nil }
        if data.count == 4 {
            let rawValue = data.withUnsafeBytes { $0.loadUnaligned(as: UInt32.self) }
            return Int64(Int32(bitPattern: rawValue))
        }
        if data.count == 8 {
            let rawValue = data.withUnsafeBytes { $0.loadUnaligned(as: UInt64.self) }
            return Int64(bitPattern: rawValue)
        }
        return nil
    }

    var string: String? {
        guard case let .raw(data) = self else { return nil }
        var reader = MMKVReader(bytes: Array(data), offset: 0)
        guard let length = reader.readVarInt(),
              let stringData = reader.read(count: Int(length)),
              reader.offset == data.count,
              let value = String(data: stringData, encoding: .utf8) else {
            return nil
        }
        return value
    }
}
