import AppKit
import Carbon
import Foundation

/// Floating native macOS text input panel used when dictating while a remote
/// desktop client (Microsoft Remote Desktop, Sunlogin, ToDesk, etc.) is active.
///
/// Remote desktop apps intercept keyboard/IME context and often prevent WeType
/// (微信输入法) from turning speech into pasteable clipboard text when no local
/// text field is focused. Activating this tiny native NSTextView gives WeType a
/// real macOS text input target, captures the final committed text, copies it
/// to NSPasteboard (which RDP clipboard redirection syncs straight to Windows),
/// hides the panel, restores focus to the remote desktop, and optionally sends
/// Cmd+V.
final class RemotePasteRelay: NSObject, NSTextViewDelegate {
    static let remoteDesktopBundleIDs: Set<String> = [
        "com.microsoft.rdc.osx.beta",
        "com.microsoft.rdc.macos",
        "com.microsoft.rdc.osx",
        "com.microsoft.windowsapp",
        "com.oray.sunlogin.macclient",
        "com.oray.sunlogin",
        "com.youqu.todesk.mac",
        "tv.parsec.www",
        "com.carriez.RustDesk",
        "com.teamviewer.TeamViewer",
        "com.philandro.anydesk",
        "com.apple.ScreenSharing",
    ]

    var isEnabled: Bool {
        get { UserDefaults.standard.object(forKey: Self.enabledKey) as? Bool ?? true }
        set { UserDefaults.standard.set(newValue, forKey: Self.enabledKey) }
    }

    var autoPasteEnabled: Bool {
        get { UserDefaults.standard.object(forKey: Self.autoPasteKey) as? Bool ?? false }
        set { UserDefaults.standard.set(newValue, forKey: Self.autoPasteKey) }
    }

    private static let enabledKey = "remotePasteRelayEnabled"
    private static let autoPasteKey = "remotePasteRelayAutoPaste"

    private var panel: NSPanel?
    private var textView: RelayTextView?
    private var statusLabel: NSTextField?
    private var targetApp: NSRunningApplication?
    private var isActive = false
    private var keyReleased = false
    private var finalizeWorkItem: DispatchWorkItem?
    private var timeoutWorkItem: DispatchWorkItem?
    private var onPasteCallback: (() -> Void)?

    var onStatusMessage: ((String) -> Void)?
    var onPerformPaste: (() -> Void)?
    var onWillShowPanel: (() -> Void)?

    /// Returns true if the current frontmost application is a known remote desktop client.
    func isFrontmostRemoteDesktop() -> Bool {
        guard let bundleID = NSWorkspace.shared.frontmostApplication?.bundleIdentifier else {
            return false
        }
        return Self.remoteDesktopBundleIDs.contains(bundleID)
    }

    /// Returns true when the relay panel is already capturing or should be activated for the current frontmost app.
    func shouldActivateForCurrentApp() -> Bool {
        guard isEnabled else { return false }
        return isActive || isFrontmostRemoteDesktop()
    }

    var isPanelVisible: Bool {
        isActive && (panel?.isVisible == true)
    }

    /// Shows the compact native input panel and takes focus so WeType can commit text cleanly.
    func beginSession(onPaste: (() -> Void)? = nil) {
        onPasteCallback = onPaste ?? onPerformPaste
        finalizeWorkItem?.cancel()
        finalizeWorkItem = nil
        timeoutWorkItem?.cancel()
        timeoutWorkItem = nil
        keyReleased = false

        if !isActive {
            let front = NSWorkspace.shared.frontmostApplication
            if let front, front.bundleIdentifier != Bundle.main.bundleIdentifier {
                targetApp = front
            }
        }

        ensurePanel()
        guard let panel, let textView, let statusLabel else { return }

        if !isActive {
            textView.string = ""
        }
        statusLabel.stringValue = "正在听写… 松开后自动复制到剪贴板"
        positionPanel(panel)

        isActive = true
        // Hide background settings window so NSApp.activate only brings the tiny relay panel forward.
        onWillShowPanel?()
        NSApp.activate(ignoringOtherApps: true)
        panel.makeKeyAndOrderFront(nil)
        panel.makeFirstResponder(textView)
    }

    /// Marks the voice button as released and starts the commit/auto-copy timer.
    func buttonReleased() {
        guard isActive else { return }
        keyReleased = true
        statusLabel?.stringValue = "正在等待输入法落字…"

        let currentText = committedText()
        if !currentText.isEmpty {
            scheduleFinalize(delay: 0.35)
        } else {
            scheduleTimeout(delay: 4.0)
        }
    }

    /// Immediately finishes or cancels the panel and returns focus to the remote desktop.
    func cancelAndRestoreFocus() {
        finalizeWorkItem?.cancel()
        finalizeWorkItem = nil
        timeoutWorkItem?.cancel()
        timeoutWorkItem = nil
        isActive = false
        keyReleased = false
        panel?.orderOut(nil)
        if let app = targetApp, !app.isTerminated {
            app.activate(options: [])
        }
        targetApp = nil
    }

    // MARK: - NSTextViewDelegate

    func textDidChange(_ notification: Notification) {
        guard isActive else { return }
        let text = committedText()
        if !text.isEmpty {
            timeoutWorkItem?.cancel()
            timeoutWorkItem = nil
            statusLabel?.stringValue = keyReleased ? "即将复制并返回远程桌面…" : "已收到文字…"
            if keyReleased {
                scheduleFinalize(delay: 0.35)
            }
        }
    }

    // MARK: - Internal helpers

    private func committedText() -> String {
        guard let textView else { return "" }
        if textView.hasMarkedText() {
            return ""
        }
        return textView.string.trimmingCharacters(in: .whitespacesAndNewlines)
    }

    private func scheduleFinalize(delay: TimeInterval) {
        finalizeWorkItem?.cancel()
        let work = DispatchWorkItem { [weak self] in
            self?.finalizeIfReady()
        }
        finalizeWorkItem = work
        DispatchQueue.main.asyncAfter(deadline: .now() + delay, execute: work)
    }

    private func scheduleTimeout(delay: TimeInterval) {
        timeoutWorkItem?.cancel()
        let work = DispatchWorkItem { [weak self] in
            guard let self, self.isActive else { return }
            let text = self.committedText()
            if !text.isEmpty {
                self.finalizeIfReady()
            } else {
                self.onStatusMessage?("远程桌面语音中转未收到文字，已返回原窗口。")
                self.cancelAndRestoreFocus()
            }
        }
        timeoutWorkItem = work
        DispatchQueue.main.asyncAfter(deadline: .now() + delay, execute: work)
    }

    private func finalizeIfReady() {
        guard isActive else { return }
        guard let textView else {
            cancelAndRestoreFocus()
            return
        }
        if textView.hasMarkedText() {
            // Wait briefly for IME composition to finish
            scheduleFinalize(delay: 0.25)
            return
        }

        let text = textView.string.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !text.isEmpty else {
            scheduleTimeout(delay: 2.0)
            return
        }

        let pasteboard = NSPasteboard.general
        pasteboard.clearContents()
        pasteboard.setString(text, forType: .string)

        let shouldAutoPaste = autoPasteEnabled
        let savedTarget = targetApp
        let pasteAction = onPasteCallback

        finalizeWorkItem?.cancel()
        finalizeWorkItem = nil
        timeoutWorkItem?.cancel()
        timeoutWorkItem = nil
        isActive = false
        keyReleased = false
        panel?.orderOut(nil)
        targetApp = nil

        if let savedTarget, !savedTarget.isTerminated {
            savedTarget.activate(options: [])
        }

        if shouldAutoPaste, let pasteAction {
            DispatchQueue.main.asyncAfter(deadline: .now() + 0.16) {
                pasteAction()
            }
            onStatusMessage?("已复制并自动粘贴（\(text.count) 字）。")
        } else {
            onStatusMessage?("已复制到剪贴板（\(text.count) 字），在远程桌面按 Cmd+V 即可粘贴。")
        }
    }

    private func ensurePanel() {
        if panel != nil { return }

        let p = NSPanel(
            contentRect: NSRect(x: 0, y: 0, width: 420, height: 112),
            styleMask: [.titled, .utilityWindow],
            backing: .buffered,
            defer: false
        )
        p.title = "RemoteTalk 语音暂存（远程桌面）"
        p.level = .floating
        p.isFloatingPanel = true
        p.hidesOnDeactivate = false
        p.collectionBehavior = [.canJoinAllSpaces, .fullScreenAuxiliary]
        p.isReleasedWhenClosed = false

        let container = NSView(frame: NSRect(x: 0, y: 0, width: 420, height: 112))

        let label = NSTextField(labelWithString: "正在听写… 松开后自动复制到剪贴板")
        label.font = .systemFont(ofSize: 11, weight: .medium)
        label.textColor = .secondaryLabelColor
        label.frame = NSRect(x: 14, y: 84, width: 392, height: 18)
        label.autoresizingMask = [.width, .minYMargin]
        container.addSubview(label)

        let scroll = NSScrollView(frame: NSRect(x: 14, y: 14, width: 392, height: 64))
        scroll.hasVerticalScroller = true
        scroll.borderType = .bezelBorder
        scroll.autoresizingMask = [.width, .height]

        let tv = RelayTextView(frame: NSRect(x: 0, y: 0, width: 392, height: 64))
        tv.isRichText = false
        tv.isAutomaticQuoteSubstitutionEnabled = false
        tv.isAutomaticDashSubstitutionEnabled = false
        tv.font = .systemFont(ofSize: 14)
        tv.textContainerInset = NSSize(width: 6, height: 6)
        tv.isVerticallyResizable = true
        tv.isHorizontallyResizable = false
        tv.autoresizingMask = [.width]
        tv.delegate = self
        tv.onEscape = { [weak self] in
            self?.cancelAndRestoreFocus()
        }
        tv.onReturn = { [weak self] in
            self?.finalizeIfReady()
        }
        scroll.documentView = tv
        container.addSubview(scroll)

        p.contentView = container
        panel = p
        textView = tv
        statusLabel = label
    }

    private func positionPanel(_ panel: NSPanel) {
        let screen = NSScreen.main ?? NSScreen.screens.first
        guard let visible = screen?.visibleFrame else { return }
        let x = visible.midX - panel.frame.width / 2
        let y = visible.minY + 90
        panel.setFrameOrigin(NSPoint(x: x, y: y))
    }
}

private final class RelayTextView: NSTextView {
    var onEscape: (() -> Void)?
    var onReturn: (() -> Void)?

    override func keyDown(with event: NSEvent) {
        if event.keyCode == 53 && !hasMarkedText() {
            onEscape?()
            return
        }
        if event.keyCode == 36 && !hasMarkedText() {
            onReturn?()
            return
        }
        super.keyDown(with: event)
    }
}
