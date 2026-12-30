import AppKit
import ApplicationServices
import CoreGraphics
import IOKit
import IOKit.hid
import IOKit.hidsystem

struct Hotkey: Codable, Equatable {
    let keyCode: Int64
    let flags: UInt64

    var isFn: Bool {
        keyCode == 63 && flags & ~CGEventFlags.maskSecondaryFn.rawValue == 0
    }
}

enum RemoteActionKind: String, Codable, CaseIterable, Identifiable {
    case passthrough
    case none
    case holdShortcut
    case tapShortcut
    case volumeUp
    case volumeDown
    case mute
    case playPause
    case mediaPrevious
    case mediaNext

    var id: String { rawValue }

    var title: String {
        switch self {
        case .passthrough: return "保留系统默认"
        case .none: return "不执行动作"
        case .holdShortcut: return "按住快捷键"
        case .tapShortcut: return "单击快捷键"
        case .volumeUp: return "音量增加"
        case .volumeDown: return "音量减少"
        case .mute: return "静音"
        case .playPause: return "播放 / 暂停"
        case .mediaPrevious: return "上一个"
        case .mediaNext: return "下一个"
        }
    }

    var needsHotkey: Bool {
        self == .holdShortcut || self == .tapShortcut
    }

    var systemKeyType: Int32? {
        switch self {
        case .volumeUp: return Int32(NX_KEYTYPE_SOUND_UP)
        case .volumeDown: return Int32(NX_KEYTYPE_SOUND_DOWN)
        case .mute: return Int32(NX_KEYTYPE_MUTE)
        case .playPause: return Int32(NX_KEYTYPE_PLAY)
        case .mediaPrevious: return Int32(NX_KEYTYPE_REWIND)
        case .mediaNext: return Int32(NX_KEYTYPE_FAST)
        default: return nil
        }
    }
}

struct RemoteAction: Codable, Equatable {
    var kind: RemoteActionKind
    var hotkey: Hotkey?

    init(kind: RemoteActionKind = .passthrough, hotkey: Hotkey? = nil) {
        self.kind = kind
        self.hotkey = hotkey
    }
}

private struct ModifierBinding {
    let keyCode: Int64
    let flag: CGEventFlags
    let deviceMask: UInt64
}

private struct HeldAction {
    let button: RemoteButton?
    let hotkey: Hotkey
}

enum ChromecastPreset {
    static let vendorID = 0x18D1
    static let productID = 0x9450

    private static let indexedConsumerDescriptor = Data([
        0x05, 0x0c, 0x09, 0x01, 0xa1, 0x01, 0x85, 0x01,
        0x0a, 0x9e, 0x01, 0x09, 0xcd, 0x09, 0x42, 0x09, 0x43,
        0x09, 0x44, 0x09, 0x45, 0x09, 0x41, 0x09, 0xe2,
        0x0a, 0x21, 0x02, 0x0a, 0x23, 0x02, 0x0a, 0x24, 0x02,
        0x09, 0xe9, 0x09, 0xea, 0x09, 0x77, 0x09, 0x78,
        0x09, 0x79, 0x09, 0x89, 0x15, 0x01, 0x25, 0x11,
        0x95, 0x02, 0x75, 0x08, 0x81, 0x00, 0xc0,
    ])

    private static let indexedUsages: [UInt16?] = [
        0x019E, nil, 0x0042, 0x0043, 0x0044, 0x0045,
        0x0041, 0x00E2, nil, 0x0223, 0x0224, 0x00E9,
        0x00EA, 0x0077, 0x0078, nil, 0x0089,
    ]

    private static let consumerButtons: [UInt16: RemoteButton] = [
        0x0042: .up,
        0x0043: .down,
        0x0044: .left,
        0x0045: .right,
        0x0041: .ok,
        0x0224: .back,
        0x0223: .home,
        0x00E9: .volumeUp,
        0x00EA: .volumeDown,
        0x00E2: .mute,
        0x0077: .youtube,
        0x0078: .netflix,
        0x019E: .power,
        0x0089: .cast,
        0x0189: .cast,
    ]

    static func usesIndexedConsumerLayout(_ descriptor: Data?) -> Bool {
        guard let descriptor, descriptor.count >= indexedConsumerDescriptor.count else { return false }
        return descriptor.prefix(indexedConsumerDescriptor.count) == indexedConsumerDescriptor
    }

    static func buttons(reportID: UInt32, data: Data, descriptor: Data?) -> Set<RemoteButton>? {
        if usesIndexedConsumerLayout(descriptor) {
            guard reportID == 1 else { return nil }
            var bytes = Array(data)
            if bytes.count == 1, bytes.first == 0 { return [] }
            if bytes.count == 3, bytes.first == 1 { bytes.removeFirst() }
            if bytes.count == 1 { bytes.append(0) }
            guard bytes.count == 2, bytes.allSatisfy({ Int($0) <= indexedUsages.count }) else {
                return nil
            }
            return Set(bytes.compactMap { index -> RemoteButton? in
                guard index != 0, let usage = indexedUsages[Int(index) - 1] else { return nil }
                return consumerButtons[usage]
            })
        }

        guard reportID == 2 else { return nil }
        var bytes = Array(data)
        if bytes.count % 2 == 1, bytes.first == 2 { bytes.removeFirst() }
        guard !bytes.isEmpty, bytes.count % 2 == 0 else { return nil }
        var buttons = Set<RemoteButton>()
        for offset in stride(from: 0, to: bytes.count, by: 2) {
            let usage = UInt16(bytes[offset]) | UInt16(bytes[offset + 1]) << 8
            if let button = consumerButtons[usage] {
                buttons.insert(button)
            }
        }
        return buttons
    }
}

final class KeyBridge: NSObject {
    private let enabledKeyName = "mappingEnabled"
    private static let actionsDefaultsKey = "remoteButtonActions"
    private let injectedEventMarker: Int64 = 0x52544C4B
    private let deviceModifierMaskBits: UInt64 = 0x1 | 0x2 | 0x4 | 0x8 | 0x10 | 0x20 | 0x40 | 0x2000
    private var modifierMask: UInt64 {
        CGEventFlags.maskShift.rawValue
            | CGEventFlags.maskControl.rawValue
            | CGEventFlags.maskAlternate.rawValue
            | CGEventFlags.maskCommand.rawValue
            | CGEventFlags.maskSecondaryFn.rawValue
            | deviceModifierMaskBits
    }

    private var eventTap: CFMachPort?
    private var runLoopSource: CFRunLoopSource?
    private var hidManager: IOHIDManager?
    private var hidDescriptors: [ObjectIdentifier: Data] = [:]
    private var hidDevices = Set<ObjectIdentifier>()
    private var hidDeviceButtons: [ObjectIdentifier: Set<RemoteButton>] = [:]
    private var hidSeized = false
    private var activeRemoteButtons = Set<RemoteButton>()
    private var suppressedNativeKeys = Set<Int64>()
    private var suppressedSystemKeys = Set<Int32>()
    private(set) var isCapturing = false
    private var captureModifierKeyCode: Int64?
    private var captureModifierFlags: UInt64 = 0
    private var captureFnKeyPressed = false
    private var heldAction: HeldAction?
    private var injectedModifiers: [ModifierBinding] = []
    private var injectedPrimaryModifier = false
    private var injectedPrimaryDeviceMask: UInt64 = 0
    private var actions: [RemoteButton: RemoteAction]

    var onStateChange: (() -> Void)?
    var onCapture: ((Hotkey) -> Void)?
    var onError: ((String) -> Void)?
    var onHoldActionBegin: ((RemoteButton, Hotkey, @escaping () -> Void) -> Bool)?
    var onHoldActionEnd: ((RemoteButton) -> Void)?
    private var delayedActionWorkItem: DispatchWorkItem?
    private var testActionWorkItem: DispatchWorkItem?

    var mappingEnabled: Bool {
        get { UserDefaults.standard.object(forKey: enabledKeyName) as? Bool ?? true }
        set {
            UserDefaults.standard.set(newValue, forKey: enabledKeyName)
            if newValue {
                startHIDMonitoring()
            } else {
                stopHIDMonitoring()
                resetAllActions()
            }
            onStateChange?()
        }
    }

    var configuredMappingCount: Int {
        actions.values.reduce(0) { $0 + ($1.kind == .passthrough ? 0 : 1) }
    }

    var isRunning: Bool { eventTap != nil }
    var hidConnected: Bool { !hidDevices.isEmpty }
    var hidExclusive: Bool { hidSeized }

    override init() {
        actions = Self.loadActions()
        super.init()
    }

    deinit {
        stop()
    }

    func start() -> Bool {
        stop()
        guard CGPreflightListenEventAccess() else {
            onError?("请先在“系统设置 → 隐私与安全性 → 输入监控”中允许 RemoteTalk。")
            return false
        }

        let keyDownMask = UInt64(1) << CGEventType.keyDown.rawValue
        let keyUpMask = UInt64(1) << CGEventType.keyUp.rawValue
        let flagsChangedMask = UInt64(1) << CGEventType.flagsChanged.rawValue
        let systemDefinedMask = UInt64(1) << UInt32(NSEvent.EventType.systemDefined.rawValue)
        let timeoutMask = UInt64(1) << CGEventType.tapDisabledByTimeout.rawValue
        let userInputMask = UInt64(1) << CGEventType.tapDisabledByUserInput.rawValue
        let mask: CGEventMask = keyDownMask
            | keyUpMask
            | flagsChangedMask
            | systemDefinedMask
            | timeoutMask
            | userInputMask

        let observer = Unmanaged.passUnretained(self).toOpaque()
        guard let tap = CGEvent.tapCreate(
            tap: .cghidEventTap,
            place: .headInsertEventTap,
            options: .defaultTap,
            eventsOfInterest: CGEventMask(mask),
            callback: keyEventTapCallback as CGEventTapCallBack,
            userInfo: observer
        ) else {
            onError?("无法监听按键，请检查辅助功能和输入监控权限。")
            return false
        }

        eventTap = tap
        runLoopSource = CFMachPortCreateRunLoopSource(kCFAllocatorDefault, tap, 0)
        if let source = runLoopSource {
            CFRunLoopAddSource(CFRunLoopGetMain(), source, .commonModes)
        }
        CGEvent.tapEnable(tap: tap, enable: true)
        startHIDMonitoring()
        onStateChange?()
        return true
    }

    func stop() {
        stopHIDMonitoring()
        if let tap = eventTap {
            CGEvent.tapEnable(tap: tap, enable: false)
        }
        if let source = runLoopSource {
            CFRunLoopRemoveSource(CFRunLoopGetMain(), source, .commonModes)
        }
        eventTap = nil
        runLoopSource = nil
        clearCaptureState()
        resetAllActions()
        onStateChange?()
    }

    func beginCapture() {
        endHeldAction()
        clearCaptureState()
        isCapturing = true
        onStateChange?()
    }

    func cancelCapture() {
        clearCaptureState()
        onStateChange?()
    }

    func action(for button: RemoteButton) -> RemoteAction {
        actions[button] ?? RemoteAction(kind: .passthrough)
    }

    func setAction(_ action: RemoteAction, for button: RemoteButton) {
        if heldAction?.button == button {
            endHeldAction()
        }
        if action.kind == .passthrough {
            actions.removeValue(forKey: button)
        } else {
            actions[button] = action
        }
        saveActions()
        onStateChange?()
    }

    func displayName(for hotkey: Hotkey?) -> String {
        guard let hotkey else { return "未录入" }
        if hotkey.isFn { return "Fn" }
        let parts = modifierNames(hotkey.flags)
        if (54...62).contains(hotkey.keyCode) {
            return parts.isEmpty ? keyName(hotkey.keyCode) : parts.joined(separator: " + ")
        }
        return (parts + [keyName(hotkey.keyCode)]).joined(separator: " + ")
    }

    func summary(for action: RemoteAction) -> String {
        switch action.kind {
        case .passthrough, .none: return action.kind.title
        case .holdShortcut, .tapShortcut:
            return "\(action.kind.title) · \(displayName(for: action.hotkey))"
        default:
            return action.kind.title
        }
    }

    func testHotkey(_ hotkey: Hotkey) {
        guard AXIsProcessTrusted() else {
            onError?("请先允许辅助功能，才能发送快捷键。")
            return
        }
        testActionWorkItem?.cancel()
        endHeldAction()
        beginAction(hotkey, button: nil)
        let work = DispatchWorkItem { [weak self] in
            self?.testActionWorkItem = nil
            self?.endHeldAction()
        }
        testActionWorkItem = work
        DispatchQueue.main.asyncAfter(deadline: .now() + 0.8, execute: work)
    }

    func testAction(_ button: RemoteButton) {
        guard AXIsProcessTrusted() else {
            onError?("请先允许辅助功能，才能测试动作。")
            return
        }
        testActionWorkItem?.cancel()
        endHeldAction()
        let action = action(for: button)
        performAction(action, button: button, isRelease: false)
        if action.kind == .holdShortcut {
            let work = DispatchWorkItem { [weak self] in
                self?.testActionWorkItem = nil
                self?.performAction(action, button: button, isRelease: true)
            }
            testActionWorkItem = work
            DispatchQueue.main.asyncAfter(deadline: .now() + 0.8, execute: work)
        } else {
            performAction(action, button: button, isRelease: true)
        }
    }

    func handle(event: CGEvent, type: CGEventType) -> CGEvent? {
        if event.getIntegerValueField(.eventSourceUserData) == injectedEventMarker {
            return event
        }

        if type == .tapDisabledByTimeout || type == .tapDisabledByUserInput {
            endHeldAction()
            captureModifierKeyCode = nil
            captureModifierFlags = 0
            captureFnKeyPressed = false
            if let tap = eventTap {
                CGEvent.tapEnable(tap: tap, enable: true)
            }
            return event
        }

        if isCapturing {
            return handleCapture(event, type: type)
        }

        if type == .keyDown || type == .keyUp || type == .flagsChanged {
            let keyCode = event.getIntegerValueField(.keyboardEventKeycode)
            if suppressedNativeKeys.contains(keyCode) {
                return nil
            }
        }

        if type.rawValue == UInt32(NSEvent.EventType.systemDefined.rawValue),
           let nsEvent = NSEvent(cgEvent: event) {
            let keyType = Int32((nsEvent.data1 & 0xFFFF0000) >> 16)
            if suppressedSystemKeys.contains(keyType) {
                return nil
            }
        }

        return event
    }

    private func handleCapture(_ event: CGEvent, type: CGEventType) -> CGEvent? {
        let keyCode = event.getIntegerValueField(.keyboardEventKeycode)
        let repeatKey = event.getIntegerValueField(.keyboardEventAutorepeat) != 0

        if type == .flagsChanged {
            if keyCode == 63 {
                captureFnKeyPressed = event.flags.contains(.maskSecondaryFn)
            }
            var flags = event.flags.rawValue & modifierMask
            if !captureFnKeyPressed {
                flags &= ~CGEventFlags.maskSecondaryFn.rawValue
            }
            if let modifierFlag = Self.modifierFlag(for: keyCode),
               CGEventFlags(rawValue: flags).contains(modifierFlag) {
                captureModifierKeyCode = keyCode
                captureModifierFlags = flags
            } else if flags == 0 {
                if let modifierKeyCode = captureModifierKeyCode, captureModifierFlags != 0 {
                    finishCapture(Hotkey(
                        keyCode: modifierKeyCode,
                        flags: captureModifierFlags
                    ))
                }
            } else {
                captureModifierKeyCode = nil
                captureModifierFlags = flags
            }
            return nil
        }

        guard type == .keyDown, !repeatKey else { return nil }
        var flags = event.flags.rawValue & modifierMask
        // macOS automatically sets maskSecondaryFn on arrow/nav keys (e.g. Left Arrow),
        // and some Bluetooth keyboards set it unexpectedly. Only keep Fn if the physical Fn key (63) is held.
        if !captureFnKeyPressed {
            flags &= ~CGEventFlags.maskSecondaryFn.rawValue
        }
        finishCapture(Hotkey(keyCode: keyCode, flags: flags))
        return nil
    }

    private func finishCapture(_ hotkey: Hotkey) {
        clearCaptureState()
        endHeldAction()
        onCapture?(hotkey)
        onStateChange?()
    }

    private func clearCaptureState() {
        isCapturing = false
        captureModifierKeyCode = nil
        captureModifierFlags = 0
        captureFnKeyPressed = false
    }

    private static func modifierFlag(for keyCode: Int64) -> CGEventFlags? {
        switch keyCode {
        case 54, 55: return .maskCommand
        case 56, 60: return .maskShift
        case 58, 61: return .maskAlternate
        case 59, 62: return .maskControl
        case 63: return .maskSecondaryFn
        default: return nil
        }
    }

    private func performAction(_ action: RemoteAction, button: RemoteButton, isRelease: Bool) {
        switch action.kind {
        case .passthrough:
            if isRelease {
                if heldAction?.button == button { endHeldAction() }
            } else if let keyCode = Self.nativeKeyCode(for: button) {
                if heldAction == nil {
                    beginAction(Hotkey(keyCode: keyCode, flags: 0), button: button)
                }
            } else if let keyType = Self.nativeSystemKey(for: button) {
                postSystemKey(keyType)
            }
        case .none:
            if isRelease, heldAction?.button == button { endHeldAction() }
        case .holdShortcut:
            guard let hotkey = action.hotkey else { return }
            if isRelease {
                delayedActionWorkItem?.cancel()
                delayedActionWorkItem = nil
                if heldAction?.button == button { endHeldAction() }
                onHoldActionEnd?(button)
            } else if heldAction == nil {
                let startHotkey = { [weak self] in
                    guard let self, self.heldAction == nil else { return }
                    self.beginAction(hotkey, button: button)
                }
                if onHoldActionBegin?(button, hotkey, startHotkey) == true {
                    return
                }
                startHotkey()
            }
        case .tapShortcut:
            guard !isRelease, let hotkey = action.hotkey else { return }
            beginAction(hotkey, button: button)
            endHeldAction()
        case .volumeUp, .volumeDown, .mute, .playPause, .mediaPrevious, .mediaNext:
            guard !isRelease, let keyType = action.kind.systemKeyType else { return }
            postSystemKey(keyType)
        }
    }

    func triggerRemoteButtonDown(_ button: RemoteButton) {
        remoteButtonDown(button)
    }

    func triggerRemoteButtonUp(_ button: RemoteButton) {
        remoteButtonUp(button)
    }

    private func remoteButtonDown(_ button: RemoteButton) {
        if let keyCode = Self.nativeKeyCode(for: button) {
            suppressedNativeKeys.insert(keyCode)
        }
        if let keyType = Self.nativeSystemKey(for: button) {
            suppressedSystemKeys.insert(keyType)
        }
        guard mappingEnabled else { return }
        performAction(action(for: button), button: button, isRelease: false)
    }

    private func remoteButtonUp(_ button: RemoteButton) {
        if let keyCode = Self.nativeKeyCode(for: button) {
            suppressedNativeKeys.remove(keyCode)
        }
        if let keyType = Self.nativeSystemKey(for: button) {
            suppressedSystemKeys.remove(keyType)
        }
        performAction(action(for: button), button: button, isRelease: true)
    }

    private static func deviceModifierMask(for keyCode: Int64) -> UInt64 {
        switch keyCode {
        case 54: return 0x10
        case 55: return 0x8
        case 56: return 0x2
        case 60: return 0x4
        case 58: return 0x20
        case 61: return 0x40
        case 59: return 0x1
        case 62: return 0x2000
        case 57: return CGEventFlags.maskAlphaShift.rawValue
        case 63: return CGEventFlags.maskSecondaryFn.rawValue
        default: return 0
        }
    }

    private func beginAction(_ hotkey: Hotkey, button: RemoteButton?) {
        guard heldAction == nil else { return }
        var flags = CGEventSource.flagsState(.combinedSessionState)
        injectedModifiers.removeAll()
        injectedPrimaryModifier = false
        injectedPrimaryDeviceMask = 0

        let primaryBit = primaryModifierBit(for: hotkey)
        for binding in modifierBindings(hotkey.flags) where binding.flag != primaryBit {
            if !flags.contains(binding.flag) {
                flags.insert(binding.flag)
                if binding.deviceMask != 0 {
                    flags.insert(CGEventFlags(rawValue: binding.deviceMask))
                }
                post(.flagsChanged, keyCode: binding.keyCode, flags: flags)
                injectedModifiers.append(binding)
            }
        }

        if let primaryBit {
            if !flags.contains(primaryBit) {
                let deviceMask = Self.deviceModifierMask(for: hotkey.keyCode)
                flags.insert(primaryBit)
                if deviceMask != 0 {
                    flags.insert(CGEventFlags(rawValue: deviceMask))
                }
                post(.flagsChanged, keyCode: hotkey.keyCode, flags: flags)
                injectedPrimaryModifier = true
                injectedPrimaryDeviceMask = deviceMask
            }
        } else {
            flags.insert(CGEventFlags(rawValue: hotkey.flags))
            for binding in modifierBindings(hotkey.flags) where binding.deviceMask != 0 {
                flags.insert(CGEventFlags(rawValue: binding.deviceMask))
            }
            post(.keyDown, keyCode: hotkey.keyCode, flags: flags)
        }
        heldAction = HeldAction(button: button, hotkey: hotkey)
    }

    private func endHeldAction() {
        testActionWorkItem?.cancel()
        testActionWorkItem = nil
        guard let heldAction else { return }
        let hotkey = heldAction.hotkey
        var flags = CGEventSource.flagsState(.combinedSessionState)
        flags.insert(CGEventFlags(rawValue: hotkey.flags))
        for binding in injectedModifiers {
            flags.insert(binding.flag)
            if binding.deviceMask != 0 {
                flags.insert(CGEventFlags(rawValue: binding.deviceMask))
            }
        }

        if let primaryBit = primaryModifierBit(for: hotkey) {
            if injectedPrimaryModifier {
                flags.remove(primaryBit)
                if injectedPrimaryDeviceMask != 0 {
                    flags.remove(CGEventFlags(rawValue: injectedPrimaryDeviceMask))
                }
                post(.flagsChanged, keyCode: hotkey.keyCode, flags: flags)
            }
        } else {
            post(.keyUp, keyCode: hotkey.keyCode, flags: flags)
        }

        for binding in injectedModifiers.reversed() {
            flags.remove(binding.flag)
            if binding.deviceMask != 0 {
                flags.remove(CGEventFlags(rawValue: binding.deviceMask))
            }
            post(.flagsChanged, keyCode: binding.keyCode, flags: flags)
        }

        self.heldAction = nil
        injectedModifiers.removeAll()
        injectedPrimaryModifier = false
        injectedPrimaryDeviceMask = 0
    }

    func scheduleDelayedHoldStart(_ work: @escaping () -> Void, delay: TimeInterval) {
        delayedActionWorkItem?.cancel()
        let item = DispatchWorkItem { [weak self] in
            self?.delayedActionWorkItem = nil
            work()
        }
        delayedActionWorkItem = item
        DispatchQueue.main.asyncAfter(deadline: .now() + delay, execute: item)
    }

    func sendPasteCommand() {
        let leftCmdMask = Self.deviceModifierMask(for: 55)
        let cmdFlags = CGEventFlags(rawValue: CGEventFlags.maskCommand.rawValue | leftCmdMask)
        let vKeyCode: Int64 = 9 // 'V'
        post(.flagsChanged, keyCode: 55, flags: cmdFlags)
        post(.keyDown, keyCode: vKeyCode, flags: cmdFlags)
        post(.keyUp, keyCode: vKeyCode, flags: cmdFlags)
        post(.flagsChanged, keyCode: 55, flags: [])
    }

    private func resetAllActions() {
        delayedActionWorkItem?.cancel()
        delayedActionWorkItem = nil
        testActionWorkItem?.cancel()
        testActionWorkItem = nil
        endHeldAction()
        suppressedNativeKeys.removeAll()
        suppressedSystemKeys.removeAll()
    }

    private func primaryModifierBit(for hotkey: Hotkey) -> CGEventFlags? {
        if hotkey.isFn { return .maskSecondaryFn }
        if let flag = Self.modifierFlag(for: hotkey.keyCode),
           CGEventFlags(rawValue: hotkey.flags).contains(flag) {
            return flag
        }
        return nil
    }

    private func modifierBindings(_ rawFlags: UInt64) -> [ModifierBinding] {
        let flags = CGEventFlags(rawValue: rawFlags)
        var bindings: [ModifierBinding] = []
        if flags.contains(.maskSecondaryFn) {
            bindings.append(ModifierBinding(keyCode: 63, flag: .maskSecondaryFn, deviceMask: 0))
        }
        let pairs: [(flag: CGEventFlags, leftKey: Int64, leftMask: UInt64, rightKey: Int64, rightMask: UInt64)] = [
            (.maskControl, 59, 0x1, 62, 0x2000),
            (.maskAlternate, 58, 0x20, 61, 0x40),
            (.maskCommand, 55, 0x8, 54, 0x10),
            (.maskShift, 56, 0x2, 60, 0x4),
        ]
        for pair in pairs where flags.contains(pair.flag) {
            let useRight = (rawFlags & pair.rightMask) != 0 && (rawFlags & pair.leftMask) == 0
            bindings.append(ModifierBinding(
                keyCode: useRight ? pair.rightKey : pair.leftKey,
                flag: pair.flag,
                deviceMask: useRight ? pair.rightMask : pair.leftMask
            ))
        }
        return bindings
    }

    private func modifierNames(_ rawFlags: UInt64) -> [String] {
        let flags = CGEventFlags(rawValue: rawFlags)
        var names: [String] = []
        if flags.contains(.maskSecondaryFn) { names.append("Fn") }
        if flags.contains(.maskAlphaShift) { names.append("Caps Lock") }
        if flags.contains(.maskControl) { names.append("Control") }
        if flags.contains(.maskAlternate) { names.append("Option") }
        if flags.contains(.maskCommand) { names.append("Command") }
        if flags.contains(.maskShift) { names.append("Shift") }
        return names
    }

    private func post(_ type: CGEventType, keyCode: Int64, flags: CGEventFlags) {
        guard let source = CGEventSource(stateID: .privateState),
              let event = CGEvent(keyboardEventSource: source, virtualKey: CGKeyCode(keyCode), keyDown: true) else {
            return
        }
        event.type = type
        event.flags = flags
        event.setIntegerValueField(.eventSourceUserData, value: injectedEventMarker)
        event.post(tap: .cghidEventTap)
    }

    private func postSystemKey(_ keyType: Int32) {
        let timestamp = ProcessInfo.processInfo.systemUptime
        for keyState in [0xA, 0xB] {
            let data1 = Int((UInt(bitPattern: Int(keyType)) << 16) | (UInt(keyState) << 8))
            let event = NSEvent.otherEvent(
                with: .systemDefined,
                location: .zero,
                modifierFlags: [],
                timestamp: timestamp,
                windowNumber: 0,
                context: nil,
                subtype: NSEvent.EventSubtype(rawValue: 8)!.rawValue,
                data1: data1,
                data2: 0
            )
            if let cgEvent = event?.cgEvent {
                cgEvent.setIntegerValueField(.eventSourceUserData, value: injectedEventMarker)
                cgEvent.post(tap: .cghidEventTap)
            }
        }
    }

    private func startHIDMonitoring() {
        guard eventTap != nil, mappingEnabled, CGPreflightListenEventAccess(), hidManager == nil else { return }
        if openHIDManager(seize: true) { return }
        if openHIDManager(seize: false) {
            onError?("遥控器正在共享监听；若出现原按键与自定义动作同时触发，请退出其他占用遥控器的应用。")
        } else {
            onError?("无法打开 Chromecast 遥控器，请确认它已通过蓝牙连接到此 Mac。")
        }
    }

    private func openHIDManager(seize: Bool) -> Bool {
        let manager = IOHIDManagerCreate(kCFAllocatorDefault, IOOptionBits(kIOHIDOptionsTypeNone))
        IOHIDManagerSetDeviceMatching(manager, [
            kIOHIDVendorIDKey: Int(ChromecastPreset.vendorID),
            kIOHIDProductIDKey: Int(ChromecastPreset.productID),
        ] as CFDictionary)

        let context = Unmanaged.passUnretained(self).toOpaque()
        IOHIDManagerRegisterDeviceMatchingCallback(manager, chromecastDeviceMatched, context)
        IOHIDManagerRegisterDeviceRemovalCallback(manager, chromecastDeviceRemoved, context)
        IOHIDManagerRegisterInputReportCallback(manager, chromecastInputReport, context)
        IOHIDManagerScheduleWithRunLoop(manager, CFRunLoopGetMain(), CFRunLoopMode.commonModes.rawValue)
        hidManager = manager
        hidSeized = seize

        let options = seize ? kIOHIDOptionsTypeSeizeDevice : kIOHIDOptionsTypeNone
        let result = IOHIDManagerOpen(manager, IOOptionBits(options))
        guard result == kIOReturnSuccess else {
            closeHIDManager()
            hidDevices.removeAll()
            hidDescriptors.removeAll()
            hidDeviceButtons.removeAll()
            activeRemoteButtons.removeAll()
            return false
        }

        if let devices = IOHIDManagerCopyDevices(manager) as? Set<IOHIDDevice> {
            for device in devices {
                hidDeviceMatched(device)
            }
        }
        onStateChange?()
        return true
    }

    private func closeHIDManager() {
        guard let manager = hidManager else { return }
        IOHIDManagerUnscheduleFromRunLoop(manager, CFRunLoopGetMain(), CFRunLoopMode.commonModes.rawValue)
        IOHIDManagerRegisterInputReportCallback(manager, nil, nil)
        IOHIDManagerRegisterDeviceMatchingCallback(manager, nil, nil)
        IOHIDManagerRegisterDeviceRemovalCallback(manager, nil, nil)
        IOHIDManagerClose(manager, IOOptionBits(kIOHIDOptionsTypeNone))
        hidManager = nil
        hidSeized = false
    }

    private func stopHIDMonitoring() {
        closeHIDManager()
        hidDevices.removeAll()
        hidDescriptors.removeAll()
        hidDeviceButtons.removeAll()
        refreshActiveRemoteButtons()
        resetAllActions()
        onStateChange?()
    }

    fileprivate func hidDeviceMatched(_ device: IOHIDDevice) {
        let deviceID = ObjectIdentifier(device)
        guard !hidDevices.contains(deviceID), hidManager != nil else { return }
        let usagePage = (IOHIDDeviceGetProperty(device, kIOHIDPrimaryUsagePageKey as CFString) as? NSNumber)?.intValue
        let descriptor = IOHIDDeviceGetProperty(device, kIOHIDReportDescriptorKey as CFString) as? Data
        guard usagePage == 0x0C || usagePage == 0x01 || ChromecastPreset.usesIndexedConsumerLayout(descriptor) else {
            return
        }
        hidDevices.insert(deviceID)
        hidDescriptors[deviceID] = descriptor
        hidDeviceButtons[deviceID] = []
        onStateChange?()
    }

    fileprivate func hidDeviceRemoved(_ device: IOHIDDevice) {
        let deviceID = ObjectIdentifier(device)
        guard hidDevices.remove(deviceID) != nil else { return }
        hidDeviceButtons.removeValue(forKey: deviceID)
        hidDescriptors.removeValue(forKey: deviceID)
        refreshActiveRemoteButtons()
        onStateChange?()
    }

    fileprivate func hidInputReport(device: IOHIDDevice, reportID: UInt32, data: Data) {
        let deviceID = ObjectIdentifier(device)
        guard hidDevices.contains(deviceID),
              let buttons = ChromecastPreset.buttons(
                reportID: reportID,
                data: data,
                descriptor: hidDescriptors[deviceID]
              ) else { return }
        hidDeviceButtons[deviceID] = buttons
        refreshActiveRemoteButtons()
    }

    private func refreshActiveRemoteButtons() {
        var allButtons = Set<RemoteButton>()
        for buttons in hidDeviceButtons.values {
            allButtons.formUnion(buttons)
        }
        let pressed = allButtons.subtracting(activeRemoteButtons)
        let released = activeRemoteButtons.subtracting(allButtons)
        activeRemoteButtons = allButtons
        for button in RemoteButton.allCases where pressed.contains(button) {
            remoteButtonDown(button)
        }
        for button in RemoteButton.allCases.reversed() where released.contains(button) {
            remoteButtonUp(button)
        }
    }

    private func saveActions() {
        let encoded = Dictionary(uniqueKeysWithValues: actions.map { ($0.key.rawValue, $0.value) })
        guard let data = try? JSONEncoder().encode(encoded) else { return }
        UserDefaults.standard.set(data, forKey: Self.actionsDefaultsKey)
    }

    private static func loadActions() -> [RemoteButton: RemoteAction] {
        guard let data = UserDefaults.standard.data(forKey: Self.actionsDefaultsKey),
              let decoded = try? JSONDecoder().decode([String: RemoteAction].self, from: data) else {
            return [:]
        }
        var result: [RemoteButton: RemoteAction] = [:]
        for (rawValue, action) in decoded {
            guard let button = RemoteButton(rawValue: rawValue), action.kind != .passthrough else { continue }
            result[button] = action
        }
        return result
    }

    private static func nativeKeyCode(for button: RemoteButton) -> Int64? {
        switch button {
        case .up: return 126
        case .down: return 125
        case .left: return 123
        case .right: return 124
        case .ok: return 36
        case .back: return 53
        case .home: return 115
        case .power: return 90
        default: return nil
        }
    }

    private static func nativeSystemKey(for button: RemoteButton) -> Int32? {
        switch button {
        case .volumeUp: return Int32(NX_KEYTYPE_SOUND_UP)
        case .volumeDown: return Int32(NX_KEYTYPE_SOUND_DOWN)
        case .mute: return Int32(NX_KEYTYPE_MUTE)
        case .cast: return Int32(NX_KEYTYPE_PLAY)
        case .youtube: return Int32(NX_KEYTYPE_REWIND)
        case .netflix: return Int32(NX_KEYTYPE_FAST)
        default: return nil
        }
    }

    private func keyName(_ keyCode: Int64) -> String {
        let names: [Int64: String] = [
            0: "A", 1: "S", 2: "D", 3: "F", 4: "H", 5: "G", 6: "Z", 7: "X",
            8: "C", 9: "V", 11: "B", 12: "Q", 13: "W", 14: "E", 15: "R",
            16: "Y", 17: "T", 18: "1", 19: "2", 20: "3", 21: "4", 22: "6",
            23: "5", 24: "=", 25: "9", 26: "7", 27: "-", 28: "8", 29: "0",
            30: "]", 31: "O", 32: "U", 33: "[", 34: "I", 35: "P", 36: "Return",
            37: "L", 38: "J", 39: "'", 40: "K", 41: ";", 42: "\\", 43: ",",
            44: "/", 45: "N", 46: "M", 47: ".", 48: "Tab", 49: "Space",
            50: "`", 51: "Delete", 53: "Escape", 54: "右 Command", 55: "左 Command",
            56: "左 Shift", 57: "Caps Lock", 58: "左 Option", 59: "左 Control",
            60: "右 Shift", 61: "右 Option", 62: "右 Control", 63: "Fn",
            64: "F17", 65: "数字键盘 .", 67: "数字键盘 *", 69: "数字键盘 +",
            71: "数字键盘 Clear", 75: "数字键盘 /", 76: "数字键盘 Enter", 78: "数字键盘 -",
            80: "F18", 81: "数字键盘 =", 82: "数字键盘 0", 83: "数字键盘 1",
            84: "数字键盘 2", 85: "数字键盘 3", 86: "数字键盘 4", 87: "数字键盘 5",
            88: "数字键盘 6", 89: "数字键盘 7", 91: "数字键盘 8", 92: "数字键盘 9",
            96: "F5", 97: "F6", 98: "F7", 99: "F3", 100: "F8", 101: "F9",
            103: "F11", 105: "F13", 106: "F16", 107: "F14", 109: "F10",
            111: "F12", 113: "F15", 114: "Insert", 115: "Home", 116: "Page Up",
            117: "Delete", 118: "F4", 119: "End", 120: "F2", 121: "Page Down",
            122: "F1", 123: "左方向", 124: "右方向", 125: "下方向", 126: "上方向"
        ]
        return names[keyCode] ?? "按键 \(keyCode)"
    }
}

private func keyEventTapCallback(
    proxy: CGEventTapProxy,
    type: CGEventType,
    event: CGEvent,
    refcon: UnsafeMutableRawPointer?
) -> Unmanaged<CGEvent>? {
    guard let refcon else { return Unmanaged.passUnretained(event) }
    let bridge = Unmanaged<KeyBridge>.fromOpaque(refcon).takeUnretainedValue()
    guard let result = bridge.handle(event: event, type: type) else { return nil }
    return Unmanaged.passUnretained(result)
}

private func chromecastDeviceMatched(
    context: UnsafeMutableRawPointer?,
    result: IOReturn,
    sender: UnsafeMutableRawPointer?,
    device: IOHIDDevice
) {
    guard let context, result == kIOReturnSuccess else { return }
    Unmanaged<KeyBridge>.fromOpaque(context).takeUnretainedValue().hidDeviceMatched(device)
}

private func chromecastDeviceRemoved(
    context: UnsafeMutableRawPointer?,
    result: IOReturn,
    sender: UnsafeMutableRawPointer?,
    device: IOHIDDevice
) {
    guard let context, result == kIOReturnSuccess else { return }
    Unmanaged<KeyBridge>.fromOpaque(context).takeUnretainedValue().hidDeviceRemoved(device)
}

private func chromecastInputReport(
    context: UnsafeMutableRawPointer?,
    result: IOReturn,
    sender: UnsafeMutableRawPointer?,
    type: IOHIDReportType,
    reportID: UInt32,
    report: UnsafeMutablePointer<UInt8>,
    reportLength: CFIndex
) {
    guard let context, result == kIOReturnSuccess, let sender, reportLength > 0 else { return }
    let device = Unmanaged<IOHIDDevice>.fromOpaque(sender).takeUnretainedValue()
    let data = Data(bytes: report, count: reportLength)
    Unmanaged<KeyBridge>.fromOpaque(context).takeUnretainedValue()
        .hidInputReport(device: device, reportID: reportID, data: data)
}
