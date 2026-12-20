import AppKit
import ApplicationServices
import Combine
import CoreGraphics
import SwiftUI

final class SettingsModel: ObservableObject {
    @Published var enabled: Bool
    @Published private(set) var voiceConfiguration: WeTypeVoiceConfiguration
    @Published private(set) var selectedRemoteButton: RemoteButton?
    @Published private(set) var isCapturing = false
    @Published private(set) var recordingButton: RemoteButton?
    @Published private(set) var accessibilityGranted = false
    @Published private(set) var inputMonitoringGranted = false
    @Published private(set) var bridgeRunning = false
    @Published var statusMessage = ""

    // ATVV Remote Microphone state
    @Published var remoteMicEnabled: Bool
    @Published var autoSwitchDefaultInput: Bool
    @Published var remoteMicGain: Double
    @Published private(set) var atvvState: ATVVConnectionState = .disabled
    @Published private(set) var audioLevel: Float = 0
    @Published private(set) var loopbackDevices: [AudioDeviceDescriptor] = []
    @Published var selectedAudioDeviceUID: String?
    @Published private(set) var driverInstalled = false
    @Published private(set) var isManualMicOpen = false
    @Published var remotePasteRelayEnabled: Bool
    @Published var remotePasteRelayAutoPaste: Bool

    let bridge: KeyBridge
    let atvvClient = ATVVRemoteClient()
    let audioRouter = VirtualAudioRouter()
    let pasteRelay = RemotePasteRelay()
    private let voiceDetector: WeTypeVoiceDetector
    private var delayedStopWorkItem: DispatchWorkItem?
    private var delayedPressWorkItem: DispatchWorkItem?
    private var voiceSessionGeneration: UInt64 = 0
    private static let remoteButtonDefaultsKey = "selectedRemoteButton"
    private static let remoteMicEnabledKey = "remoteMicEnabled"
    private static let autoSwitchInputKey = "remoteMicAutoSwitchInput"
    private static let remoteMicGainKey = "remoteMicGain"
    private static let targetDeviceUIDKey = "remoteMicTargetUID"
    var requestAccessibility: () -> Void = {}
    var requestInputMonitoring: () -> Void = {}

    init(bridge: KeyBridge) {
        self.bridge = bridge
        voiceDetector = WeTypeVoiceDetector()
        voiceConfiguration = voiceDetector.detect()
        enabled = bridge.mappingEnabled
        remoteMicEnabled = UserDefaults.standard.object(forKey: Self.remoteMicEnabledKey) as? Bool ?? true
        autoSwitchDefaultInput = UserDefaults.standard.object(forKey: Self.autoSwitchInputKey) as? Bool ?? true
        let storedGain = UserDefaults.standard.double(forKey: Self.remoteMicGainKey)
        remoteMicGain = storedGain > 0 ? min(4.0, max(1.0, storedGain)) : 2.0
        selectedAudioDeviceUID = UserDefaults.standard.string(forKey: Self.targetDeviceUIDKey)
        selectedRemoteButton = RemoteButton(
            rawValue: UserDefaults.standard.string(forKey: Self.remoteButtonDefaultsKey) ?? ""
        ) ?? .back

        remotePasteRelayEnabled = pasteRelay.isEnabled
        remotePasteRelayAutoPaste = pasteRelay.autoPasteEnabled
        audioRouter.autoSwitchDefaultInput = autoSwitchDefaultInput
        audioRouter.selectDevice(uid: selectedAudioDeviceUID)
        refreshAudioDevices()
        configurePasteRelay()
        configureATVVClient()
    }

    private func configurePasteRelay() {
        pasteRelay.onStatusMessage = { [weak self] msg in
            DispatchQueue.main.async {
                self?.statusMessage = msg
            }
        }
        pasteRelay.onPerformPaste = { [weak self] in
            self?.bridge.sendPasteCommand()
        }
        bridge.onHoldActionBegin = { [weak self] button, hotkey, startHotkey in
            guard let self else { return false }
            let isVoiceTrigger = (button == .assistant)
                || (self.voiceConfiguration.shortcut != nil && self.voiceConfiguration.shortcut == hotkey)
            guard isVoiceTrigger, self.pasteRelay.shouldActivateForCurrentApp() else {
                return false
            }
            DispatchQueue.main.async {
                self.pasteRelay.beginSession()
                self.bridge.scheduleDelayedHoldStart(startHotkey, delay: 0.08)
            }
            return true
        }
        bridge.onHoldActionEnd = { [weak self] _ in
            DispatchQueue.main.async {
                self?.pasteRelay.buttonReleased()
            }
        }
    }

    func setRemotePasteRelayEnabled(_ value: Bool) {
        remotePasteRelayEnabled = value
        pasteRelay.isEnabled = value
        if !value {
            pasteRelay.cancelAndRestoreFocus()
        }
    }

    func setRemotePasteRelayAutoPaste(_ value: Bool) {
        remotePasteRelayAutoPaste = value
        pasteRelay.autoPasteEnabled = value
    }

    private func configureATVVClient() {
        atvvClient.gain = Float(remoteMicGain)
        atvvClient.enabled = remoteMicEnabled
        atvvClient.onStateChange = { [weak self] newState in
            DispatchQueue.main.async {
                guard let self else { return }
                self.atvvState = newState
                if !newState.isStreaming {
                    self.isManualMicOpen = false
                }
                self.bridge.onStateChange?()
            }
        }
        atvvClient.onAudioLevel = { [weak self] level in
            DispatchQueue.main.async {
                self?.audioLevel = level
            }
        }
        atvvClient.onPCMFrames = { [weak self] samples, sampleRate in
            self?.audioRouter.pushMonoPCM(samples, inputSampleRate: sampleRate)
        }
        atvvClient.onStreamStarted = { [weak self] _ in
            guard let self else { return }
            self.delayedStopWorkItem?.cancel()
            self.delayedStopWorkItem = nil
            if !self.audioRouter.startStream() {
                DispatchQueue.main.async {
                    self.statusMessage = "未检测到已加载的 RemoteTalk Mic 驱动，请先点击“安装 / 重新安装驱动”。"
                }
            }
        }
        atvvClient.onStreamStopped = { [weak self] in
            guard let self else { return }
            self.delayedStopWorkItem?.cancel()
            let gen = self.voiceSessionGeneration
            let work = DispatchWorkItem { [weak self] in
                guard let self, self.voiceSessionGeneration == gen, !self.atvvClient.state.isStreaming else { return }
                self.audioRouter.stopStream()
            }
            self.delayedStopWorkItem = work
            DispatchQueue.main.asyncAfter(deadline: .now() + 0.25, execute: work)
        }
        atvvClient.onVoiceButtonPressed = { [weak self] in
            DispatchQueue.main.async {
                guard let self else { return }
                self.voiceSessionGeneration &+= 1
                let gen = self.voiceSessionGeneration
                self.delayedStopWorkItem?.cancel()
                self.delayedStopWorkItem = nil
                self.delayedPressWorkItem?.cancel()

                // Switch default input to the virtual mic BEFORE triggering the input method hotkey
                if self.remoteMicEnabled {
                    _ = self.audioRouter.startStream()
                    let pressWork = DispatchWorkItem { [weak self] in
                        guard let self, self.voiceSessionGeneration == gen else { return }
                        self.bridge.triggerRemoteButtonDown(.assistant)
                    }
                    self.delayedPressWorkItem = pressWork
                    DispatchQueue.main.asyncAfter(deadline: .now() + 0.06, execute: pressWork)
                } else {
                    self.bridge.triggerRemoteButtonDown(.assistant)
                }
            }
        }
        atvvClient.onVoiceButtonReleased = { [weak self] in
            DispatchQueue.main.async {
                guard let self else { return }
                self.delayedPressWorkItem?.cancel()
                self.delayedPressWorkItem = nil
                self.bridge.triggerRemoteButtonUp(.assistant)
            }
        }
    }

    func startRemoteMicIfNeeded() {
        refreshAudioDevices()
        if remoteMicEnabled {
            atvvClient.startIfNeeded()
        }
    }

    func stopRemoteMic() {
        delayedPressWorkItem?.cancel()
        delayedPressWorkItem = nil
        delayedStopWorkItem?.cancel()
        delayedStopWorkItem = nil
        atvvClient.stop()
        audioRouter.stopStream()
    }

    func setRemoteMicEnabled(_ value: Bool) {
        remoteMicEnabled = value
        UserDefaults.standard.set(value, forKey: Self.remoteMicEnabledKey)
        atvvClient.enabled = value
        if !value {
            audioRouter.stopStream()
            isManualMicOpen = false
            audioLevel = 0
        }
        statusMessage = value ? "已启用 ATVV 遥控器麦克风。" : "已关闭 ATVV 遥控器麦克风（仅使用按键映射）。"
    }

    func setAutoSwitchDefaultInput(_ value: Bool) {
        autoSwitchDefaultInput = value
        UserDefaults.standard.set(value, forKey: Self.autoSwitchInputKey)
        audioRouter.autoSwitchDefaultInput = value
    }

    func setRemoteMicGain(_ value: Double) {
        let clamped = min(4.0, max(1.0, value))
        remoteMicGain = clamped
        UserDefaults.standard.set(clamped, forKey: Self.remoteMicGainKey)
        atvvClient.gain = Float(clamped)
    }

    func setSelectedAudioDeviceUID(_ uid: String?) {
        selectedAudioDeviceUID = uid
        if let uid {
            UserDefaults.standard.set(uid, forKey: Self.targetDeviceUIDKey)
        } else {
            UserDefaults.standard.removeObject(forKey: Self.targetDeviceUIDKey)
        }
        audioRouter.selectDevice(uid: uid)
    }

    func refreshAudioDevices() {
        driverInstalled = audioRouter.isDriverInstalledOnDisk
        loopbackDevices = audioRouter.availableLoopbackDevices
        if let current = selectedAudioDeviceUID,
           !loopbackDevices.contains(where: { $0.uid == current }) {
            selectedAudioDeviceUID = audioRouter.activeDevice?.uid
        } else if selectedAudioDeviceUID == nil {
            selectedAudioDeviceUID = audioRouter.activeDevice?.uid
        }
    }

    func reconnectATVV() {
        refreshAudioDevices()
        atvvClient.reconnect()
        statusMessage = "正在重新搜索遥控器 ATVV 蓝牙语音服务…"
    }

    func toggleManualMicTest() {
        guard isRemoteTalkMicReady else {
            statusMessage = "请先安装并加载 RemoteTalk Mic 驱动。"
            return
        }
        guard atvvState.isReady else {
            statusMessage = "ATVV 语音服务尚未就绪，请先确认遥控器已连接并允许蓝牙权限。"
            return
        }
        if isManualMicOpen || atvvState.isStreaming {
            atvvClient.closeMic()
            isManualMicOpen = false
            statusMessage = "已关闭遥控器麦克风测试。"
        } else {
            isManualMicOpen = true
            _ = audioRouter.startStream()
            atvvClient.openMic()
            statusMessage = "已打开遥控器麦克风，请对着遥控器说话测试电平…"
        }
    }

    var remoteMicDriverStatusText: String {
        if let active = audioRouter.activeDevice {
            return "RemoteTalk Mic 已就绪（\(Int(active.sampleRate)) Hz · USB 伪装模式）"
        }
        if driverInstalled {
            return "已安装驱动文件，但 CoreAudio 尚未加载（请点击“重新安装驱动”，更新到最新版后自动重启音频服务）"
        }
        return "尚未安装 RemoteTalk Mic 驱动；安装后才可使用遥控器内置麦克风（不依赖向日葵等第三方虚拟声卡）"
    }

    var isRemoteTalkMicReady: Bool {
        audioRouter.activeDevice != nil
    }

    var canInstallBundledDriver: Bool {
        bundledDriverInstallScriptURL != nil && bundledDriverBundleURL != nil
    }

    private var bundledDriverBundleURL: URL? {
        Bundle.main.resourceURL?.appendingPathComponent("Driver/RemoteTalkMic.driver")
            .takeIfExists()
    }

    private var bundledDriverInstallScriptURL: URL? {
        Bundle.main.resourceURL?.appendingPathComponent("Driver/install_driver.sh")
            .takeIfExists()
    }

    private var bundledDriverUninstallScriptURL: URL? {
        Bundle.main.resourceURL?.appendingPathComponent("Driver/uninstall_driver.sh")
            .takeIfExists()
    }

    func installBundledDriver() {
        guard let script = bundledDriverInstallScriptURL,
              let driver = bundledDriverBundleURL else {
            statusMessage = "未找到内置驱动文件，请先运行 ./build.sh 重新构建。"
            return
        }
        runPrivilegedShell(command: "\"\(script.path)\" \"\(driver.path)\"") { [weak self] ok, detail in
            guard let self else { return }
            DispatchQueue.main.asyncAfter(deadline: .now() + 1.2) {
                self.refreshAudioDevices()
                if ok {
                    self.selectedAudioDeviceUID = self.audioRouter.activeDevice?.uid
                    self.statusMessage = self.audioRouter.activeDevice?.isRemoteTalkMic == true
                        ? "RemoteTalk Mic 驱动已安装并加载成功。"
                        : "驱动已复制并重启 coreaudiod。若系统未显示 RemoteTalk Mic，可能是 macOS 拦截了 ad-hoc 签名 HAL 插件。"
                } else {
                    self.statusMessage = "安装取消或失败：\(detail)"
                }
            }
        }
    }

    func uninstallBundledDriver() {
        guard let script = bundledDriverUninstallScriptURL else {
            statusMessage = "未找到内置卸载脚本。"
            return
        }
        audioRouter.stopStream()
        runPrivilegedShell(command: "\"\(script.path)\"") { [weak self] ok, detail in
            guard let self else { return }
            DispatchQueue.main.asyncAfter(deadline: .now() + 1.0) {
                self.refreshAudioDevices()
                self.statusMessage = ok ? "已卸载 RemoteTalk Mic 驱动。" : "卸载取消或失败：\(detail)"
            }
        }
    }

    private func runPrivilegedShell(command: String, completion: @escaping (Bool, String) -> Void) {
        let escaped = command
            .replacingOccurrences(of: "\\", with: "\\\\")
            .replacingOccurrences(of: "\"", with: "\\\"")
        let source = "do shell script \"\(escaped)\" with administrator privileges"
        DispatchQueue.global(qos: .userInitiated).async {
            var errorInfo: NSDictionary?
            let script = NSAppleScript(source: source)
            _ = script?.executeAndReturnError(&errorInfo)
            DispatchQueue.main.async {
                if let errorInfo {
                    let msg = (errorInfo[NSAppleScript.errorMessage] as? String) ?? "未知错误"
                    completion(false, msg)
                } else {
                    completion(true, "")
                }
            }
        }
    }

    var canRecordHotkey: Bool {
        inputMonitoringGranted && bridgeRunning
    }

    var canUseMapping: Bool {
        accessibilityGranted && inputMonitoringGranted && bridgeRunning
    }

    var voiceKeyName: String {
        guard let shortcut = voiceConfiguration.shortcut else { return "未识别" }
        return bridge.displayName(for: shortcut)
    }

    var voiceInputMode: String {
        voiceConfiguration.mode.title
    }

    var canTestVoiceHotkey: Bool {
        voiceConfiguration.mode == .pushToTalk
            && voiceConfiguration.shortcut != nil
            && canUseMapping
            && !isCapturing
    }

    var selectedAction: RemoteAction {
        guard let selectedRemoteButton else { return RemoteAction() }
        return bridge.action(for: selectedRemoteButton)
    }

    var configuredMappingCount: Int {
        bridge.configuredMappingCount
    }

    var canTestSelectedAction: Bool {
        guard let selectedRemoteButton else { return false }
        let action = bridge.action(for: selectedRemoteButton)
        return action.kind != .passthrough
            && action.kind != .none
            && (!action.kind.needsHotkey || action.hotkey != nil)
            && canUseMapping
            && !isCapturing
    }

    var statusTitle: String {
        if !inputMonitoringGranted { return "需要输入监控权限" }
        if !bridgeRunning { return "按键监听未启动" }
        if !accessibilityGranted { return "需要辅助功能权限" }
        if isCapturing { return "正在录入目标快捷键" }
        if !enabled { return "按键映射已暂停" }
        if !bridge.hidConnected { return "遥控器未连接" }
        if configuredMappingCount == 0 { return "遥控器已连接，请设置按钮动作" }
        return "遥控器已连接，按键映射已启用"
    }

    var statusDetail: String {
        if !bridge.hidConnected {
            return "G9N9N · 未连接 · 等待蓝牙 HID 连接"
        }
        let mode = bridge.hidExclusive ? "独占监听" : "共享监听"
        return "G9N9N · 已连接 · \(mode) · \(configuredMappingCount) 个按钮已配置"
    }

    func refresh() {
        enabled = bridge.mappingEnabled
        voiceConfiguration = voiceDetector.detect()
        isCapturing = bridge.isCapturingHotkey
        accessibilityGranted = AXIsProcessTrusted()
        inputMonitoringGranted = CGPreflightListenEventAccess()
        bridgeRunning = bridge.isRunning
    }

    func refreshVoiceConfiguration() {
        voiceConfiguration = voiceDetector.detect()
        if voiceConfiguration.shortcut != nil {
            statusMessage = "识别已刷新：\(voiceKeyName) · \(voiceInputMode)。"
        } else {
            statusMessage = voiceConfiguration.message
        }
    }

    func setEnabled(_ value: Bool) {
        enabled = value
        bridge.mappingEnabled = value
    }

    func selectRemoteButton(_ button: RemoteButton) {
        selectedRemoteButton = button
        UserDefaults.standard.set(button.rawValue, forKey: Self.remoteButtonDefaultsKey)
        statusMessage = "已选择“\(button.title)”，可在右侧设置动作。"
    }

    func setSelectedActionKind(_ kind: RemoteActionKind) {
        guard let button = selectedRemoteButton else { return }
        var action = bridge.action(for: button)
        action.kind = kind
        if kind.needsHotkey {
            if action.hotkey == nil { action.hotkey = voiceConfiguration.shortcut }
        } else {
            action.hotkey = nil
        }
        bridge.setAction(action, for: button)
        statusMessage = "“\(button.title)”已设为“\(kind.title)”。"
        refresh()
    }

    func recordSelectedHotkey() {
        guard let button = selectedRemoteButton else { return }
        guard canRecordHotkey else {
            statusMessage = "请先允许输入监控，再录入目标快捷键。"
            return
        }
        recordingButton = button
        bridge.beginCapture(.hotkey)
        statusMessage = "请为“\(button.title)”按住 Fn 等修饰键再按目标键，或单独按一个键。"
        refresh()
    }

    func captureCompleted(_ hotkey: Hotkey) {
        guard let target = recordingButton else { return }
        recordingButton = nil
        var action = bridge.action(for: target)
        if !action.kind.needsHotkey { action.kind = .holdShortcut }
        action.hotkey = hotkey
        bridge.setAction(action, for: target)
        statusMessage = "“\(target.title)”已保存为\(bridge.summary(for: action))。"
        refresh()
    }

    func cancelCapture() {
        bridge.cancelCapture()
        recordingButton = nil
        statusMessage = "已取消快捷键录入。"
        refresh()
    }

    func useDetectedVoiceHotkey() {
        guard let button = selectedRemoteButton else { return }
        guard let hotkey = voiceConfiguration.shortcut else {
            statusMessage = voiceConfiguration.message
            return
        }
        var action = bridge.action(for: button)
        action.kind = action.kind.needsHotkey ? action.kind : .holdShortcut
        action.hotkey = hotkey
        bridge.setAction(action, for: button)
        statusMessage = "“\(button.title)”已使用微信语音快捷键\(bridge.displayName(for: hotkey))。"
        refresh()
    }

    func restoreSelectedDefault() {
        guard let button = selectedRemoteButton else { return }
        bridge.setAction(RemoteAction(kind: .passthrough), for: button)
        statusMessage = "“\(button.title)”已恢复为系统默认行为。"
        refresh()
    }

    func testSelectedAction() {
        guard let button = selectedRemoteButton else { return }
        guard canUseMapping else {
            statusMessage = "请先授权辅助功能和输入监控。"
            return
        }
        bridge.testAction(button)
        statusMessage = "已测试“\(button.title)”的动作。"
    }

    func testVoiceHotkey() {
        guard voiceConfiguration.mode == .pushToTalk, let hotkey = voiceConfiguration.shortcut else {
            statusMessage = voiceConfiguration.mode == .toggle
                ? "当前为切换语音输入方式，请在微信输入法中直接测试。"
                : voiceConfiguration.message
            return
        }
        guard canUseMapping else {
            statusMessage = "请先授权辅助功能和输入监控。"
            return
        }
        bridge.testHotkey(hotkey)
        statusMessage = "已发送 0.8 秒微信语音快捷键\(bridge.displayName(for: hotkey))。"
    }
}

enum RemoteButton: String, CaseIterable, Identifiable, Hashable {
    case up
    case down
    case left
    case right
    case ok
    case back
    case assistant
    case home
    case mute
    case youtube
    case netflix
    case power
    case minus
    case cast
    case volumeUp
    case volumeDown

    var id: String { rawValue }

    var title: String {
        switch self {
        case .up: return "方向上"
        case .down: return "方向下"
        case .left: return "方向左"
        case .right: return "方向右"
        case .ok: return "OK"
        case .back: return "返回"
        case .assistant: return "语音 / 助手"
        case .home: return "Home"
        case .mute: return "静音"
        case .youtube: return "YouTube"
        case .netflix: return "NETFLIX"
        case .power: return "电源"
        case .minus: return "减号"
        case .cast: return "输入源 / 投屏"
        case .volumeUp: return "侧边音量 +"
        case .volumeDown: return "侧边音量 −"
        }
    }

    var iconName: String {
        switch self {
        case .up: return "arrow.up"
        case .down: return "arrow.down"
        case .left: return "arrow.left"
        case .right: return "arrow.right"
        case .ok: return "circle"
        case .back: return "chevron.left"
        case .assistant: return "mic"
        case .home: return "house"
        case .mute: return "speaker.slash"
        case .youtube: return "play.rectangle"
        case .netflix: return "film"
        case .power: return "power"
        case .minus: return "minus"
        case .cast: return "rectangle.and.arrow.up.right"
        case .volumeUp: return "speaker.wave.2"
        case .volumeDown: return "speaker.wave.1"
        }
    }

    var position: CGPoint {
        switch self {
        case .up: return CGPoint(x: 0.495, y: 0.102)
        case .down: return CGPoint(x: 0.495, y: 0.272)
        case .left: return CGPoint(x: 0.410, y: 0.187)
        case .right: return CGPoint(x: 0.580, y: 0.187)
        case .ok: return CGPoint(x: 0.495, y: 0.187)
        case .back: return CGPoint(x: 0.425, y: 0.369)
        case .assistant: return CGPoint(x: 0.566, y: 0.371)
        case .home: return CGPoint(x: 0.425, y: 0.485)
        case .mute: return CGPoint(x: 0.566, y: 0.487)
        case .youtube: return CGPoint(x: 0.426, y: 0.601)
        case .netflix: return CGPoint(x: 0.567, y: 0.602)
        case .power: return CGPoint(x: 0.427, y: 0.709)
        case .minus: return CGPoint(x: 0.497, y: 0.709)
        case .cast: return CGPoint(x: 0.566, y: 0.710)
        case .volumeUp: return CGPoint(x: 0.675, y: 0.245)
        case .volumeDown: return CGPoint(x: 0.675, y: 0.355)
        }
    }

    var isSideButton: Bool {
        self == .volumeUp || self == .volumeDown
    }

    var supportsHIDPreset: Bool {
        self != .minus
    }

    var compatibilityNote: String? {
        switch self {
        case .assistant:
            return "通过 BLE ATVV 语音协议（AB5E0001）接收。启用“遥控器麦克风”后，按住此键将自动采集遥控器内置麦克风音频，并同时触发此处配置的动作。"
        case .minus:
            return "公开 G9N9N HID 预设未包含独立的“−”键事件；如系统能发送它，RemoteTalk 会保留其原生行为。"
        default:
            return nil
        }
    }

    var markerSize: CGFloat {
        switch self {
        case .up, .down, .left, .right: return 24
        case .ok, .back, .assistant, .home, .mute, .youtube, .netflix: return 34
        case .power, .cast: return 22
        case .minus: return 18
        case .volumeUp, .volumeDown: return 22
        }
    }

    var hitTargetSize: CGFloat {
        switch self {
        case .power, .minus, .cast: return 26
        case .volumeUp, .volumeDown: return 38
        default: return 40
        }
    }

    var symbolName: String? {
        switch self {
        case .volumeUp: return "plus"
        case .volumeDown: return "minus"
        default: return nil
        }
    }
}

private struct RemoteDiagram: View {
    @ObservedObject var model: SettingsModel
    @State private var hoveredButton: RemoteButton?

    private var remoteControlImage: NSImage? {
        guard let url = Bundle.main.url(forResource: "RemoteControl", withExtension: "jpeg") else {
            return nil
        }
        return NSImage(contentsOf: url)
    }

    var body: some View {
        GeometryReader { geometry in
            ZStack {
                if let remoteControlImage {
                    Image(nsImage: remoteControlImage)
                        .resizable()
                        .interpolation(.high)
                        .aspectRatio(contentMode: .fit)
                        .frame(width: geometry.size.width, height: geometry.size.height)
                        .allowsHitTesting(false)
                }

                ForEach(RemoteButton.allCases.filter { $0.isSideButton }) { button in
                    RemoteSideConnector(
                        button: button,
                        model: model,
                        hoveredButton: $hoveredButton,
                        size: geometry.size
                    )
                }

                ForEach(RemoteButton.allCases.filter { !$0.isSideButton }) { button in
                    remoteButton(button, size: geometry.size)
                }

                ForEach(RemoteButton.allCases.filter { $0.isSideButton }) { button in
                    RemoteSideControl(
                        button: button,
                        model: model,
                        hoveredButton: $hoveredButton
                    )
                    .offset(offset(for: button, in: geometry.size))
                }

                ForEach(RemoteButton.allCases.filter { $0.isSideButton }) { button in
                    RemoteSideLabel(
                        button: button,
                        model: model,
                        hoveredButton: $hoveredButton
                    )
                    .offset(
                        x: geometry.size.width * (0.865 - 0.5),
                        y: geometry.size.height * (button.position.y - 0.5)
                    )
                }
            }
        }
        .frame(maxWidth: .infinity, maxHeight: .infinity)
    }

    private func offset(for button: RemoteButton, in size: CGSize) -> CGSize {
        CGSize(
            width: size.width * (button.position.x - 0.5),
            height: size.height * (button.position.y - 0.5)
        )
    }

    private func remoteButton(_ button: RemoteButton, size: CGSize) -> some View {
        Button {
            model.selectRemoteButton(button)
        } label: {
            ZStack {
                RemoteButtonMarker(
                    button: button,
                    selected: model.selectedRemoteButton == button,
                    configured: model.bridge.action(for: button).kind != .passthrough,
                    hovered: hoveredButton == button
                )
            }
            .frame(width: button.hitTargetSize, height: button.hitTargetSize)
            .contentShape(Rectangle())
        }
        .buttonStyle(.plain)
        .offset(offset(for: button, in: size))
        .onHover { hovering in
            hoveredButton = hovering ? button : nil
        }
        .accessibilityLabel("配置\(button.title)")
        .help("配置“\(button.title)”的动作")
    }
}

private struct RemoteSideConnector: View {
    let button: RemoteButton
    @ObservedObject var model: SettingsModel
    @Binding var hoveredButton: RemoteButton?
    let size: CGSize

    private var anchor: CGPoint {
        CGPoint(
            x: size.width * button.position.x,
            y: size.height * button.position.y
        )
    }

    private var elbow: CGPoint {
        CGPoint(x: size.width * 0.755, y: anchor.y)
    }

    private var labelCenter: CGPoint {
        CGPoint(x: size.width * 0.865, y: anchor.y)
    }

    private var lineColor: Color {
        if model.selectedRemoteButton == button { return .blue }
        if model.bridge.action(for: button).kind != .passthrough { return .orange }
        if hoveredButton == button { return .cyan }
        return .blue.opacity(0.42)
    }

    var body: some View {
        ZStack {
            Path { path in
                path.move(to: anchor)
                path.addLine(to: elbow)
                path.addLine(to: labelCenter)
            }
            .stroke(
                lineColor,
                style: StrokeStyle(
                    lineWidth: model.selectedRemoteButton == button ? 2 : 1.3,
                    lineCap: .round,
                    lineJoin: .round
                )
            )

            Circle()
                .fill(lineColor)
                .frame(width: 5, height: 5)
                .position(anchor)
        }
        .frame(width: size.width, height: size.height)
        .allowsHitTesting(false)
    }
}

private struct RemoteSideControl: View {
    let button: RemoteButton
    @ObservedObject var model: SettingsModel
    @Binding var hoveredButton: RemoteButton?

    var body: some View {
        Button {
            model.selectRemoteButton(button)
        } label: {
            ZStack {
                RemoteButtonMarker(
                    button: button,
                    selected: model.selectedRemoteButton == button,
                    configured: model.bridge.action(for: button).kind != .passthrough,
                    hovered: hoveredButton == button
                )
            }
            .frame(width: button.hitTargetSize, height: button.hitTargetSize)
            .contentShape(Rectangle())
        }
        .buttonStyle(.plain)
        .onHover { hovering in
            hoveredButton = hovering ? button : nil
        }
        .accessibilityLabel("配置\(button.title)")
        .help("配置“\(button.title)”的动作")
    }
}

private struct RemoteSideLabel: View {
    let button: RemoteButton
    @ObservedObject var model: SettingsModel
    @Binding var hoveredButton: RemoteButton?

    private var selected: Bool {
        model.selectedRemoteButton == button
    }

    private var configured: Bool {
        model.bridge.action(for: button).kind != .passthrough
    }

    private var lineColor: Color {
        if selected { return .blue }
        if configured { return .orange }
        if hoveredButton == button { return .cyan }
        return .blue.opacity(0.42)
    }

    var body: some View {
        Button {
            model.selectRemoteButton(button)
        } label: {
            HStack(spacing: 3) {
                Image(systemName: button.symbolName ?? "plus")
                Text(button == .volumeUp ? "音量 +" : "音量 −")
            }
            .font(.caption.weight(.semibold))
            .foregroundStyle(selected ? Color.blue : configured ? Color.orange : Color.secondary)
            .padding(.horizontal, 7)
            .frame(height: 26)
            .background(
                Capsule(style: .continuous)
                    .fill(selected ? Color.blue.opacity(0.16) : Color.white.opacity(0.92))
            )
            .overlay(
                Capsule(style: .continuous)
                    .stroke(lineColor, lineWidth: selected ? 1.6 : 1)
            )
        }
        .buttonStyle(.plain)
        .contentShape(Capsule())
        .onHover { hovering in
            hoveredButton = hovering ? button : nil
        }
        .accessibilityLabel("配置\(button.title)")
        .help("配置“\(button.title)”的动作")
    }
}

private struct RemoteButtonMarker: View {
    let button: RemoteButton
    let selected: Bool
    let configured: Bool
    let hovered: Bool

    private var color: Color {
        if selected { return .blue }
        if configured { return .orange }
        if hovered { return .cyan }
        if !button.supportsHIDPreset { return .gray.opacity(0.45) }
        return .blue.opacity(0.38)
    }

    private var markerFill: Color {
        if selected { return .blue.opacity(0.20) }
        if configured { return .orange.opacity(0.16) }
        if hovered { return .blue.opacity(0.12) }
        return .white.opacity(0.10)
    }

    var body: some View {
        ZStack {
            RoundedRectangle(
                cornerRadius: button.isSideButton ? 11 : button.markerSize / 2,
                style: .continuous
            )
            .stroke(
                color,
                style: StrokeStyle(
                    lineWidth: selected ? 2.5 : configured ? 1.8 : 1.2,
                    dash: button.supportsHIDPreset ? [] : [3, 2]
                )
            )
            .background(markerFill)

            if let symbolName = button.symbolName {
                Image(systemName: symbolName)
                    .font(.system(size: 15, weight: .bold))
                    .foregroundStyle(selected ? Color.blue : configured ? Color.orange : Color.secondary)
            }
        }
        .frame(width: button.markerSize, height: button.isSideButton ? 34 : button.markerSize)
        .shadow(color: .black.opacity(0.08), radius: 2, y: 1)
    }
}

struct SettingsView: View {
    @ObservedObject var model: SettingsModel

    var body: some View {
        ScrollView {
            VStack(alignment: .leading, spacing: 18) {
                header
                statusBanner

                GroupBox("映射设置") {
                    Toggle("启用按键映射", isOn: Binding(
                        get: { model.enabled },
                        set: { model.setEnabled($0) }
                    ))
                        .toggleStyle(.switch)
                        .padding(.top, 4)
                }

                if model.isCapturing {
                    captureBanner
                }

                GroupBox("遥控器按键") {
                    VStack(alignment: .leading, spacing: 12) {
                        HStack(alignment: .top, spacing: 20) {
                            RemoteDiagram(model: model)
                                .frame(width: 390, height: 390)

                            selectedButtonEditor
                                .frame(maxWidth: .infinity, alignment: .leading)
                        }
                    }
                    .padding(.top, 4)
                }

                GroupBox("遥控器麦克风（ATVV 蓝牙语音）") {
                    VStack(alignment: .leading, spacing: 12) {
                        Toggle("启用遥控器内置麦克风（ATVV over BLE）", isOn: Binding(
                            get: { model.remoteMicEnabled },
                            set: { model.setRemoteMicEnabled($0) }
                        ))
                        .toggleStyle(.switch)

                        LabeledContent("ATVV 连接状态") {
                            HStack(spacing: 8) {
                                Circle()
                                    .fill(model.atvvState.isStreaming ? Color.red : (model.atvvState.isReady ? Color.green : Color.orange))
                                    .frame(width: 8, height: 8)
                                Text(model.atvvState.title)
                                    .font(.body.weight(.semibold))
                            }
                        }

                        if model.remoteMicEnabled {
                            VStack(alignment: .leading, spacing: 6) {
                                HStack {
                                    Text("实时电平")
                                        .font(.caption)
                                        .foregroundStyle(.secondary)
                                    Spacer()
                                    Text(String(format: "增益 %.1f×", model.remoteMicGain))
                                        .font(.caption)
                                        .foregroundStyle(.secondary)
                                }
                                GeometryReader { geo in
                                    ZStack(alignment: .leading) {
                                        RoundedRectangle(cornerRadius: 4, style: .continuous)
                                            .fill(Color.secondary.opacity(0.18))
                                        RoundedRectangle(cornerRadius: 4, style: .continuous)
                                            .fill(model.atvvState.isStreaming ? Color.green : Color.blue.opacity(0.45))
                                            .frame(width: geo.size.width * CGFloat(max(0, min(1, model.audioLevel))))
                                            .animation(.linear(duration: 0.08), value: model.audioLevel)
                                    }
                                }
                                .frame(height: 8)

                                Slider(value: Binding(
                                    get: { model.remoteMicGain },
                                    set: { model.setRemoteMicGain($0) }
                                ), in: 1.0...4.0, step: 0.1)
                            }
                        }

                        Divider()

                        LabeledContent("虚拟麦克风驱动") {
                            HStack(spacing: 6) {
                                Circle()
                                    .fill(model.isRemoteTalkMicReady ? Color.green : Color.orange)
                                    .frame(width: 8, height: 8)
                                Text(model.isRemoteTalkMicReady ? "RemoteTalk Mic 已就绪" : (model.driverInstalled ? "已安装 · 未加载" : "未安装"))
                                    .font(.callout.weight(.semibold))
                                    .foregroundStyle(model.isRemoteTalkMicReady ? Color.primary : Color.orange)
                            }
                        }

                        Text(model.remoteMicDriverStatusText)
                            .font(.caption)
                            .foregroundStyle(.secondary)
                            .fixedSize(horizontal: false, vertical: true)

                        Toggle("收音时自动切换系统默认输入为 RemoteTalk Mic（松开恢复）", isOn: Binding(
                            get: { model.autoSwitchDefaultInput },
                            set: { model.setAutoSwitchDefaultInput($0) }
                        ))
                        .font(.caption)

                        HStack(spacing: 8) {
                            Button(model.isManualMicOpen || model.atvvState.isStreaming ? "停止测试收音" : "开麦测试") {
                                model.toggleManualMicTest()
                            }
                            .buttonStyle(.borderedProminent)
                            .disabled(!model.remoteMicEnabled || !model.atvvState.isReady || !model.isRemoteTalkMicReady)

                            Button("重连 ATVV") {
                                model.reconnectATVV()
                            }
                            .buttonStyle(.bordered)
                            .disabled(!model.remoteMicEnabled)

                            Button("刷新设备") {
                                model.refreshAudioDevices()
                            }
                            .buttonStyle(.bordered)

                            Spacer()

                            if model.driverInstalled && !model.isRemoteTalkMicReady {
                                Button("重新安装驱动") {
                                    model.installBundledDriver()
                                }
                                .buttonStyle(.borderedProminent)
                                .disabled(!model.canInstallBundledDriver)
                            }

                            if model.driverInstalled {
                                Button("卸载驱动") {
                                    model.uninstallBundledDriver()
                                }
                                .buttonStyle(.bordered)
                            } else {
                                Button("安装 RemoteTalk Mic 驱动") {
                                    model.installBundledDriver()
                                }
                                .buttonStyle(.borderedProminent)
                                .disabled(!model.canInstallBundledDriver)
                            }
                        }

                        if let err = model.atvvClient.lastError, !err.isEmpty {
                            Text("提示：\(err)")
                                .font(.caption)
                                .foregroundStyle(.orange)
                                .textSelection(.enabled)
                        }

                        Text("采用纯 C AudioServerPlugIn（伪装 USB 传输类型以兼容微信/豆包输入法，零 GPL 依赖），经由 IMA-ADPCM 实时解码推送至虚拟麦克风。")
                            .font(.caption)
                            .foregroundStyle(.secondary)
                            .fixedSize(horizontal: false, vertical: true)
                    }
                    .padding(.top, 4)
                }

                GroupBox("微信语音输入") {
                    VStack(alignment: .leading, spacing: 12) {
                        LabeledContent("已识别的语音输入快捷键") {
                            Text(model.voiceKeyName)
                                .font(.body.weight(.semibold))
                        }
                        LabeledContent("语音输入方式") {
                            Text(model.voiceInputMode)
                                .font(.body.weight(.semibold))
                        }
                        HStack(alignment: .firstTextBaseline, spacing: 12) {
                            Text(model.voiceConfiguration.message)
                                .font(.caption)
                                .foregroundStyle(.secondary)
                            Spacer()
                            Button("刷新识别") {
                                model.refreshVoiceConfiguration()
                            }
                            .buttonStyle(.bordered)
                        }
                        Divider()
                        Toggle("远程桌面语音中转浮窗（推荐）", isOn: Binding(
                            get: { model.remotePasteRelayEnabled },
                            set: { model.setRemotePasteRelayEnabled($0) }
                        ))
                        .toggleStyle(.switch)
                        Text("当 Microsoft Remote Desktop / 向日葵 / ToDesk 在前台时，按住语音键会自动弹出极简原生输入框接住微信输入法文字，松开后自动写入 Mac 剪贴板（通过 RDP 剪贴板共享直接可粘贴到远程电脑）。")
                            .font(.caption)
                            .foregroundStyle(.secondary)
                            .fixedSize(horizontal: false, vertical: true)
                        if model.remotePasteRelayEnabled {
                            Toggle("复制到剪贴板后自动发送 Cmd+V 粘贴到远程桌面", isOn: Binding(
                                get: { model.remotePasteRelayAutoPaste },
                                set: { model.setRemotePasteRelayAutoPaste($0) }
                            ))
                            .font(.caption)
                        }
                        Text("配合上方 ATVV 遥控器麦克风使用：按住语音键或映射按键时，先切到遥控器麦克风并解码蓝牙语音，同时触发微信输入法快捷键。")
                            .font(.caption)
                            .foregroundStyle(.secondary)
                    }
                    .padding(.top, 4)
                }

                GroupBox("系统权限") {
                    VStack(spacing: 12) {
                        PermissionRow(
                            title: "辅助功能",
                            detail: "用于模拟微信语音和自定义快捷键",
                            granted: model.accessibilityGranted
                        ) {
                            model.requestAccessibility()
                        }
                        Divider()
                        PermissionRow(
                            title: "输入监控",
                            detail: "用于接收 G9N9N 遥控器的按下和松开事件",
                            granted: model.inputMonitoringGranted
                        ) {
                            model.requestInputMonitoring()
                        }
                    }
                    .padding(.top, 4)
                }

                VStack(alignment: .leading, spacing: 10) {
                    HStack(spacing: 12) {
                        Button("测试微信按住说话（0.8 秒）") {
                            model.testVoiceHotkey()
                        }
                        .buttonStyle(.borderedProminent)
                        .disabled(!model.canTestVoiceHotkey)

                        if !model.statusMessage.isEmpty {
                            Text(model.statusMessage)
                                .font(.caption)
                                .foregroundStyle(.secondary)
                                .textSelection(.enabled)
                        }
                    }
                    Text("橙色圆圈表示该按钮已自定义；灰色虚线表示 macOS 未提供可确认的独立 HID 事件。")
                        .font(.caption)
                        .foregroundStyle(.secondary)
                }
            }
            .padding(24)
            .frame(minWidth: 590, alignment: .leading)
        }
        .frame(minWidth: 640, minHeight: 620)
    }

    @ViewBuilder
    private var selectedButtonEditor: some View {
        if let button = model.selectedRemoteButton {
            VStack(alignment: .leading, spacing: 12) {
                HStack(spacing: 12) {
                    keyIcon(button.iconName)
                    VStack(alignment: .leading, spacing: 3) {
                        Text("正在配置")
                            .font(.caption)
                            .foregroundStyle(.secondary)
                        Text(button.title)
                            .font(.title3.weight(.semibold))
                    }
                }

                Picker("按钮动作", selection: Binding(
                    get: { model.selectedAction.kind },
                    set: { model.setSelectedActionKind($0) }
                )) {
                    ForEach(RemoteActionKind.allCases) { kind in
                        Text(kind.title).tag(kind)
                    }
                }
                .pickerStyle(.menu)
                .disabled(model.isCapturing)

                if model.selectedAction.kind.needsHotkey {
                    VStack(alignment: .leading, spacing: 8) {
                        Text("目标快捷键")
                            .font(.caption)
                            .foregroundStyle(.secondary)
                        HStack(spacing: 8) {
                            Text(model.bridge.displayName(for: model.selectedAction.hotkey))
                                .font(.callout.weight(.semibold))
                                .padding(.horizontal, 10)
                                .padding(.vertical, 6)
                                .background(
                                    RoundedRectangle(cornerRadius: 7, style: .continuous)
                                        .fill(Color.blue.opacity(0.08))
                                )
                            Spacer()
                            Button(model.isCapturing && model.recordingButton == button ? "等待按键…" : "录入") {
                                model.recordSelectedHotkey()
                            }
                            .buttonStyle(.bordered)
                            .disabled(!model.canRecordHotkey || model.isCapturing)
                        }
                        HStack {
                            Button("使用微信快捷键") {
                                model.useDetectedVoiceHotkey()
                            }
                            .disabled(model.isCapturing || model.voiceConfiguration.shortcut == nil)
                            Spacer()
                        }
                        Text("这里录入的是要发送给微信或其他应用的快捷键，不是遥控器按键。")
                            .font(.caption)
                            .foregroundStyle(.secondary)
                            .fixedSize(horizontal: false, vertical: true)
                    }
                } else {
                    Text(actionDescription(for: model.selectedAction.kind))
                        .font(.caption)
                        .foregroundStyle(.secondary)
                        .fixedSize(horizontal: false, vertical: true)
                }

                if let note = button.compatibilityNote {
                    Label(note, systemImage: "exclamationmark.triangle")
                        .font(.caption)
                        .foregroundStyle(.orange)
                        .fixedSize(horizontal: false, vertical: true)
                        .padding(10)
                        .frame(maxWidth: .infinity, alignment: .leading)
                        .background(
                            RoundedRectangle(cornerRadius: 9, style: .continuous)
                                .fill(Color.orange.opacity(0.10))
                        )
                }

                HStack(spacing: 8) {
                    Button("测试所选动作") {
                        model.testSelectedAction()
                    }
                    .buttonStyle(.borderedProminent)
                    .disabled(!model.canTestSelectedAction)

                    Button("恢复系统默认") {
                        model.restoreSelectedDefault()
                    }
                    .disabled(model.selectedAction.kind == .passthrough || model.isCapturing)
                }

                Spacer(minLength: 0)
            }
        } else {
            VStack(alignment: .leading, spacing: 12) {
                keyIcon("hand.tap")
                Text("选择一个遥控器按键")
                    .font(.title3.weight(.semibold))
                Text("点击左侧示意图中的圆圈，为这个型号的固定按键设置动作或自定义快捷键。")
                    .font(.caption)
                    .foregroundStyle(.secondary)
                    .fixedSize(horizontal: false, vertical: true)
                Text("示意图右侧的“+ / −”是遥控器右侧两个音量按键。")
                    .font(.caption)
                    .foregroundStyle(.secondary)
                Spacer(minLength: 0)
            }
            .frame(maxWidth: .infinity, alignment: .leading)
        }
    }

    private func actionDescription(for kind: RemoteActionKind) -> String {
        switch kind {
        case .passthrough:
            return "保留 macOS 原本的按键行为。选择“不执行动作”可禁用这个按钮。"
        case .none:
            return "收到这个遥控器按键时不发送任何动作，也不会触发系统默认行为。"
        default:
            return "按下遥控器按键时执行此动作。"
        }
    }

    private var appIcon: NSImage? {
        guard let url = Bundle.main.url(forResource: "AppIcon", withExtension: "icns") else { return nil }
        return NSImage(contentsOf: url)
    }

    private var appVersion: String {
        guard let version = Bundle.main.infoDictionary?["CFBundleShortVersionString"] as? String,
              !version.isEmpty else { return "" }
        return "v\(version)"
    }

    private var header: some View {
        HStack(spacing: 14) {
            if let appIcon {
                Image(nsImage: appIcon)
                    .resizable()
                    .scaledToFit()
                    .frame(width: 54, height: 54)
            } else {
                ZStack {
                    RoundedRectangle(cornerRadius: 14, style: .continuous)
                        .fill(LinearGradient(colors: [.blue, .cyan], startPoint: .topLeading, endPoint: .bottomTrailing))
                    Image(systemName: "dot.radiowaves.left.and.right")
                        .font(.system(size: 26, weight: .semibold))
                        .foregroundStyle(.white)
                }
                .frame(width: 54, height: 54)
            }

            VStack(alignment: .leading, spacing: 3) {
                Text("RemoteTalk")
                    .font(.title.weight(.bold))
                Text("Chromecast G9N9N · 按键动作映射")
                    .font(.subheadline)
                    .foregroundStyle(.secondary)
            }
            Spacer()
            Text(appVersion)
                .font(.caption.weight(.medium))
                .foregroundStyle(.secondary)
        }
    }

    private var statusBanner: some View {
        HStack(spacing: 10) {
            Image(systemName: model.statusTitle == "遥控器已连接，按键映射已启用" ? "checkmark.circle.fill" : "exclamationmark.circle.fill")
                .foregroundStyle(model.statusTitle == "遥控器已连接，按键映射已启用" ? Color.green : Color.orange)
            VStack(alignment: .leading, spacing: 2) {
                Text(model.statusTitle)
                    .font(.callout.weight(.semibold))
                Text(model.statusDetail)
                    .font(.caption)
                    .foregroundStyle(.secondary)
            }
            Spacer()
        }
        .padding(14)
        .background(
            RoundedRectangle(cornerRadius: 12, style: .continuous)
                .fill((model.statusTitle == "遥控器已连接，按键映射已启用" ? Color.green : Color.orange).opacity(0.10))
        )
    }

    private var captureBanner: some View {
        HStack(spacing: 12) {
            ProgressView()
                .controlSize(.small)
            VStack(alignment: .leading, spacing: 2) {
                Text("正在录入目标快捷键")
                    .font(.callout.weight(.semibold))
                if let button = model.recordingButton {
                    Text("将保存到“\(button.title)”。按住 Fn 再按 N 可录入组合键；单独按下并松开 Fn 可录入 Fn。")
                        .font(.caption)
                        .foregroundStyle(.secondary)
                }
            }
            Spacer()
            Button("取消录入") {
                model.cancelCapture()
            }
        }
        .padding(14)
        .background(
            RoundedRectangle(cornerRadius: 12, style: .continuous)
                .fill(Color.blue.opacity(0.10))
        )
    }

    private func keyIcon(_ name: String) -> some View {
        Image(systemName: name)
            .font(.system(size: 20, weight: .medium))
            .foregroundStyle(.tint)
            .frame(width: 40, height: 40)
            .background(
                RoundedRectangle(cornerRadius: 10, style: .continuous)
                    .fill(Color.accentColor.opacity(0.10))
            )
    }
}

private struct PermissionRow: View {
    let title: String
    let detail: String
    let granted: Bool
    let action: () -> Void

    var body: some View {
        HStack(spacing: 12) {
            Image(systemName: granted ? "checkmark.circle.fill" : "xmark.circle.fill")
                .foregroundStyle(granted ? Color.green : Color.red)
                .font(.title3)
            VStack(alignment: .leading, spacing: 2) {
                Text(title)
                    .font(.callout.weight(.medium))
                Text(detail)
                    .font(.caption)
                    .foregroundStyle(.secondary)
            }
            Spacer()
            Button(granted ? "已授权" : "打开设置") {
                action()
            }
            .buttonStyle(.bordered)
            .disabled(granted)
        }
    }
}

final class SettingsWindowController: NSWindowController {
    init(model: SettingsModel) {
        let hostingView = NSHostingView(rootView: SettingsView(model: model))
        hostingView.translatesAutoresizingMaskIntoConstraints = false

        let contentView = NSView()
        contentView.addSubview(hostingView)
        NSLayoutConstraint.activate([
            hostingView.topAnchor.constraint(equalTo: contentView.topAnchor),
            hostingView.leadingAnchor.constraint(equalTo: contentView.leadingAnchor),
            hostingView.trailingAnchor.constraint(equalTo: contentView.trailingAnchor),
            hostingView.bottomAnchor.constraint(equalTo: contentView.bottomAnchor)
        ])

        let viewController = NSViewController()
        viewController.view = contentView

        let window = NSWindow(
            contentRect: NSRect(x: 0, y: 0, width: 680, height: 700),
            styleMask: [.titled, .closable, .miniaturizable, .resizable],
            backing: .buffered,
            defer: false
        )
        window.title = "RemoteTalk 设置"
        window.contentViewController = viewController
        window.minSize = NSSize(width: 640, height: 620)
        window.center()
        window.isReleasedWhenClosed = false

        super.init(window: window)
    }

        required init?(coder: NSCoder) {
        fatalError("init(coder:) has not been implemented")
    }
}

private extension URL {
    func takeIfExists() -> URL? {
        FileManager.default.fileExists(atPath: path) ? self : nil
    }
}
