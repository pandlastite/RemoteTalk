import Cocoa
import ApplicationServices
import CoreGraphics

final class AppDelegate: NSObject, NSApplicationDelegate {
    private let bridge = KeyBridge()
    private let settingsModel: SettingsModel
    private var statusItem: NSStatusItem!
    private var settingsWindow: SettingsWindowController?
    private var permissionTimer: Timer?
    private var captureTimer: Timer?
    private var wasCapturing = false
    private var lastPermissionState: (accessibility: Bool, inputMonitoring: Bool)?

    override init() {
        settingsModel = SettingsModel(bridge: bridge)
        super.init()
    }

    func applicationDidFinishLaunching(_ notification: Notification) {
        NSApp.setActivationPolicy(.accessory)
        settingsModel.requestAccessibility = { [weak self] in self?.requestAccessibility() }
        settingsModel.requestInputMonitoring = { [weak self] in self?.requestInputMonitoring() }
        settingsModel.pasteRelay.onWillShowPanel = { [weak self] in
            self?.settingsWindow?.window?.orderOut(nil)
        }
        bridge.onStateChange = { [weak self] in self?.refreshAll() }
        bridge.onCapture = { [weak self] hotkey in
            guard let self else { return }
            self.settingsModel.captureCompleted(hotkey)
            self.refreshAll()
        }
        bridge.onError = { [weak self] message in
            self?.settingsModel.statusMessage = message
            self?.refreshAll()
        }

        statusItem = NSStatusBar.system.statusItem(withLength: NSStatusItem.variableLength)
        statusItem.button?.title = "遥控"
        statusItem.button?.toolTip = "RemoteTalk：打开按键映射设置"
        refreshAll()

        permissionTimer = Timer.scheduledTimer(withTimeInterval: 1, repeats: true) { [weak self] _ in
            self?.checkPermissions()
        }
        checkPermissions()
        settingsModel.startRemoteMicIfNeeded()

        if !UserDefaults.standard.bool(forKey: "hasShownSettings") {
            showSettings()
            UserDefaults.standard.set(true, forKey: "hasShownSettings")
        }
    }

    func applicationShouldHandleReopen(_ sender: NSApplication, hasVisibleWindows flag: Bool) -> Bool {
        if !flag {
            showSettings()
        }
        return true
    }

    func applicationWillTerminate(_ notification: Notification) {
        permissionTimer?.invalidate()
        captureTimer?.invalidate()
        settingsModel.pasteRelay.cancelAndRestoreFocus()
        settingsModel.stopRemoteMic()
        bridge.onStateChange = nil
        bridge.stop()
    }

    @objc private func showSettings() {
        if settingsWindow == nil {
            settingsWindow = SettingsWindowController(model: settingsModel)
        }
        settingsModel.refreshAudioDevices()
        settingsModel.refreshVoiceConfiguration(silent: true)
        settingsModel.refresh()
        NSApp.activate(ignoringOtherApps: true)
        settingsWindow?.showWindow(nil)
        settingsWindow?.window?.makeKeyAndOrderFront(nil)
    }

    @objc private func toggleMapping() {
        bridge.mappingEnabled.toggle()
    }

    @objc private func requestAccessibility() {
        let options = [kAXTrustedCheckOptionPrompt.takeUnretainedValue() as String: true] as CFDictionary
        _ = AXIsProcessTrustedWithOptions(options)
        openSettings(.accessibility)
    }

    @objc private func requestInputMonitoring() {
        _ = CGRequestListenEventAccess()
        openSettings(.inputMonitoring)
    }

    @objc private func quit() {
        NSApp.terminate(nil)
    }

    private func checkPermissions() {
        let trusted = AXIsProcessTrusted()
        let listening = CGPreflightListenEventAccess()
        let permissionChanged = lastPermissionState?.accessibility != trusted
            || lastPermissionState?.inputMonitoring != listening
        lastPermissionState = (trusted, listening)

        if listening {
            if !bridge.isRunning {
                _ = bridge.start()
            }
        } else if bridge.isRunning {
            bridge.stop()
        }
        if permissionChanged {
            refreshAll()
        }
    }

    private func refreshAll() {
        let isCapturing = bridge.isCapturing

        if isCapturing && !wasCapturing {
            wasCapturing = true
            statusItem?.button?.title = "录入中"
            captureTimer?.invalidate()
            captureTimer = Timer.scheduledTimer(withTimeInterval: 15, repeats: false) { [weak self] _ in
                guard let self, self.bridge.isCapturing else { return }
                self.settingsModel.statusMessage = "快捷键录入超时，请重试。"
                self.bridge.cancelCapture()
            }
        } else if !isCapturing && wasCapturing {
            wasCapturing = false
            captureTimer?.invalidate()
            captureTimer = nil
            statusItem?.button?.title = "遥控"
        }

        settingsModel.refresh()
        rebuildMenu()
    }

    private func rebuildMenu() {
        let menu = NSMenu()

        addItem("打开 RemoteTalk 设置…", selector: #selector(showSettings), to: menu, keyEquivalent: ",")
        menu.addItem(.separator())

        if bridge.isCapturing {
            let item = NSMenuItem(title: "正在录入快捷键，请按一下目标按键…", action: nil, keyEquivalent: "")
            item.isEnabled = false
            menu.addItem(item)
        } else {
            addItem("按键映射：\(bridge.mappingEnabled ? "已启用" : "已暂停")",
                    selector: #selector(toggleMapping), to: menu)
        }

        let mapping = menu.addItem(withTitle: "G9N9N · \(bridge.hidConnected ? "已连接" : "未连接") · \(bridge.configuredMappingCount) 个按钮已配置",
                                   action: nil,
                                   keyEquivalent: "")
        mapping.isEnabled = false
        let micItem = menu.addItem(withTitle: "麦克风 · \(settingsModel.atvvState.title)",
                                   action: nil,
                                   keyEquivalent: "")
        micItem.isEnabled = false
        menu.addItem(.separator())

        addItem("辅助功能：\(AXIsProcessTrusted() ? "已授权" : "未授权")",
                selector: #selector(requestAccessibility), to: menu)
        addItem("输入监控：\(CGPreflightListenEventAccess() ? "已授权" : "未授权")",
                selector: #selector(requestInputMonitoring), to: menu)
        menu.addItem(.separator())
        addItem("退出 RemoteTalk", selector: #selector(quit), to: menu)

        statusItem?.menu = menu
    }

    private func addItem(
        _ title: String,
        selector: Selector,
        to menu: NSMenu,
        keyEquivalent: String = ""
    ) {
        let item = NSMenuItem(title: title, action: selector, keyEquivalent: keyEquivalent)
        item.target = self
        menu.addItem(item)
    }

    private func openSettings(_ section: SettingsSection) {
        guard let url = URL(string: section.urlString) else { return }
        NSWorkspace.shared.open(url)
    }
}

private enum SettingsSection {
    case accessibility
    case inputMonitoring

    var urlString: String {
        switch self {
        case .accessibility:
            return "x-apple.systempreferences:com.apple.preference.security?Privacy_Accessibility"
        case .inputMonitoring:
            return "x-apple.systempreferences:com.apple.preference.security?Privacy_ListenEvent"
        }
    }
}

let application = NSApplication.shared
let delegate = AppDelegate()
application.delegate = delegate
application.run()
