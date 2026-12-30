import CoreBluetooth
import Foundation

// MARK: - IMA / DVI ADPCM Decoder (ATVV v0.4 / v1.0)

final class IMAADPCMDecoder {
    private static let stepTable: [Int32] = [
        7, 8, 9, 10, 11, 12, 13, 14, 16, 17, 19, 21, 23, 25, 28, 31,
        34, 37, 41, 45, 50, 55, 60, 66, 73, 80, 88, 97, 107, 118, 130, 143,
        157, 173, 190, 209, 230, 253, 279, 307, 337, 371, 408, 449, 494, 544,
        598, 658, 724, 796, 876, 963, 1060, 1166, 1282, 1411, 1552, 1707, 1878,
        2066, 2272, 2499, 2749, 3024, 3327, 3660, 4026, 4428, 4871, 5358, 5894,
        6484, 7132, 7845, 8630, 9493, 10442, 11487, 12635, 13899, 15289, 16818,
        18500, 20350, 22385, 24623, 27086, 29794, 32767
    ]

    private static let indexTable: [Int32] = [
        -1, -1, -1, -1, 2, 4, 6, 8,
        -1, -1, -1, -1, 2, 4, 6, 8
    ]

    private var predictor: Int32 = 0
    private var stepIndex: Int32 = 0
    private var dcPrevInput: Float = 0
    private var dcPrevOutput: Float = 0

    func reset(predictor: Int32 = 0, stepIndex: Int32 = 0) {
        self.predictor = max(-32768, min(32767, predictor))
        self.stepIndex = max(0, min(88, stepIndex))
        dcPrevInput = 0
        dcPrevOutput = 0
    }

    func sync(predictor: Int16, stepIndex: UInt8) {
        self.predictor = Int32(predictor)
        self.stepIndex = max(0, min(88, Int32(stepIndex)))
    }

    func decode(data: Data, highNibbleFirst: Bool = true, gain: Float = 2.0) -> [Float] {
        guard !data.isEmpty else { return [] }
        var output = [Float]()
        output.reserveCapacity(data.count * 2)

        for byte in data {
            let n1 = highNibbleFirst ? Int32((byte >> 4) & 0x0F) : Int32(byte & 0x0F)
            let n2 = highNibbleFirst ? Int32(byte & 0x0F) : Int32((byte >> 4) & 0x0F)
            output.append(processSample(decodeNibble(n1), gain: gain))
            output.append(processSample(decodeNibble(n2), gain: gain))
        }
        return output
    }

    private func decodeNibble(_ nibble: Int32) -> Int16 {
        let step = Self.stepTable[Int(stepIndex)]
        var diff = step >> 3
        if (nibble & 0x01) != 0 { diff += step >> 2 }
        if (nibble & 0x02) != 0 { diff += step >> 1 }
        if (nibble & 0x04) != 0 { diff += step }

        if (nibble & 0x08) != 0 {
            predictor -= diff
        } else {
            predictor += diff
        }

        if predictor > 32767 { predictor = 32767 }
        else if predictor < -32768 { predictor = -32768 }

        stepIndex += Self.indexTable[Int(nibble)]
        if stepIndex < 0 { stepIndex = 0 }
        else if stepIndex > 88 { stepIndex = 88 }

        return Int16(predictor)
    }

    private func processSample(_ pcm16: Int16, gain: Float) -> Float {
        let raw = Float(pcm16) / 32768.0
        // Simple 1st-order DC blocker (removes MEMS mic offset)
        let dcRemoved = raw - dcPrevInput + 0.995 * dcPrevOutput
        dcPrevInput = raw
        dcPrevOutput = dcRemoved
        // Soft limiter with configurable gain
        let amplified = dcRemoved * gain
        return tanhf(amplified)
    }
}

// MARK: - ATVV Protocol Constants & Models

enum ATVVUUID {
    static let service = CBUUID(string: "AB5E0001-5A21-4F05-BC7D-AF01F617B664")
    static let tx      = CBUUID(string: "AB5E0002-5A21-4F05-BC7D-AF01F617B664")
    static let audio   = CBUUID(string: "AB5E0003-5A21-4F05-BC7D-AF01F617B664")
    static let control = CBUUID(string: "AB5E0004-5A21-4F05-BC7D-AF01F617B664")
}

private enum ATVVHostOpcode: UInt8 {
    case getCaps  = 0x0A
    case micOpen  = 0x0C
    case micClose = 0x0D
}

private enum ATVVRemoteOpcode: UInt8 {
    case audioStop    = 0x00
    case audioStart   = 0x04
    case startSearch  = 0x08
    case audioSync    = 0x0A
    case capsResp     = 0x0B
    case micOpenError = 0x0C
}

enum ATVVConnectionState: Equatable {
    case disabled
    case unauthorized
    case bluetoothOff
    case searching
    case connecting
    case discovering
    case ready(version: String, sampleRate: Int)
    case streaming(sampleRate: Int)
    case unavailable(reason: String)

    var title: String {
        switch self {
        case .disabled: return "已关闭"
        case .unauthorized: return "等待蓝牙权限"
        case .bluetoothOff: return "蓝牙未开启"
        case .searching: return "正在查找 ATVV 语音服务…"
        case .connecting: return "正在连接遥控器 BLE…"
        case .discovering: return "正在协商 ATVV 协议…"
        case .ready(let ver, let sr): return "就绪 · ATVV \(ver) · \(sr / 1000)kHz"
        case .streaming(let sr): return "正在收音 · \(sr / 1000)kHz ADPCM"
        case .unavailable(let reason): return reason
        }
    }

    var isReady: Bool {
        switch self {
        case .ready, .streaming: return true
        default: return false
        }
    }

    var isStreaming: Bool {
        if case .streaming = self { return true }
        return false
    }
}

private struct ATVVCapabilities {
    let majorVersion: UInt8
    let minorVersion: UInt8
    let frameSize: Int
    let selectedCodec: UInt8   // 0x01 = 8kHz, 0x02 = 16kHz
    let sampleRate: Int

    var versionString: String {
        "v\(majorVersion).\(minorVersion)"
    }

    var isV1OrNewer: Bool {
        majorVersion >= 1
    }
}

// MARK: - CoreBluetooth ATVV Client

final class ATVVRemoteClient: NSObject {
    private var central: CBCentralManager?
    private var peripheral: CBPeripheral?
    private var txChar: CBCharacteristic?
    private var audioChar: CBCharacteristic?
    private var controlChar: CBCharacteristic?
    private var discoveryTimer: Timer?
    private var capsFallbackWorkItem: DispatchWorkItem?

    private let decoder = IMAADPCMDecoder()
    private var capabilities: ATVVCapabilities?
    private var v04FrameBuffer = Data()
    private var isStreamingAudio = false
    private var manualSessionActive = false
    private var voiceButtonHeld = false
    private var didSubscribeAudio = false
    private var didSubscribeControl = false

    var enabled = true {
        didSet {
            if enabled == oldValue { return }
            if enabled {
                startIfNeeded()
            } else {
                stop()
            }
        }
    }

    var gain: Float = 2.0

    private(set) var state: ATVVConnectionState = .disabled {
        didSet {
            if state != oldValue {
                onStateChange?(state)
            }
        }
    }

    private(set) var audioLevel: Float = 0
    private(set) var lastError: String?

    var onStateChange: ((ATVVConnectionState) -> Void)?
    var onAudioLevel: ((Float) -> Void)?
    var onPCMFrames: (([Float], Int) -> Void)?
    var onVoiceButtonPressed: (() -> Void)?
    var onVoiceButtonReleased: (() -> Void)?
    var onStreamStarted: ((Int) -> Void)?
    var onStreamStopped: (() -> Void)?

    deinit {
        stop()
    }

    func startIfNeeded() {
        guard enabled else {
            state = .disabled
            return
        }
        if central == nil {
            state = .searching
            central = CBCentralManager(delegate: self, queue: .main, options: [
                CBCentralManagerOptionShowPowerAlertKey: false
            ])
        } else {
            handleCentralState()
        }
    }

    func reconnect() {
        guard enabled else { return }
        disconnectPeripheral()
        if central == nil {
            startIfNeeded()
        } else {
            handleCentralState()
        }
    }

    func stop() {
        discoveryTimer?.invalidate()
        discoveryTimer = nil
        capsFallbackWorkItem?.cancel()
        capsFallbackWorkItem = nil
        let shouldReleaseButton = voiceButtonHeld
        voiceButtonHeld = false
        if isStreamingAudio {
            sendMicClose()
        }
        disconnectPeripheral()
        central?.stopScan()
        central = nil
        setAudioLevel(0)
        state = .disabled
        if shouldReleaseButton {
            onVoiceButtonReleased?()
        }
    }

    /// Manually open the remote microphone (e.g. triggered by a mapped button or Test button).
    func openMic() {
        guard let txChar, let peripheral, state.isReady else { return }
        if isStreamingAudio { return }
        manualSessionActive = true
        sendMicOpen(peripheral: peripheral, characteristic: txChar)
    }

    /// Manually close the remote microphone.
    func closeMic() {
        manualSessionActive = false
        sendMicClose()
        if isStreamingAudio {
            finishAudioStream(notifyButtonRelease: false)
        }
    }

    // MARK: - Discovery & Connection

    private func handleCentralState() {
        guard let central, enabled else { return }
        switch central.state {
        case .poweredOn:
            lastError = nil
            discoverRemote()
            startDiscoveryTimer()
        case .unauthorized:
            discoveryTimer?.invalidate()
            discoveryTimer = nil
            central.stopScan()
            state = .unauthorized
        case .poweredOff:
            discoveryTimer?.invalidate()
            discoveryTimer = nil
            central.stopScan()
            disconnectPeripheral()
            state = .bluetoothOff
        case .unsupported:
            state = .unavailable(reason: "此 Mac 不支持 BLE 蓝牙")
        default:
            state = .searching
        }
    }

    private func startDiscoveryTimer() {
        discoveryTimer?.invalidate()
        discoveryTimer = Timer.scheduledTimer(withTimeInterval: 3.0, repeats: true) { [weak self] _ in
            guard let self, self.enabled, self.peripheral == nil else { return }
            self.discoverRemote()
        }
    }

    private func discoverRemote() {
        guard let central, central.state == .poweredOn, peripheral == nil else { return }
        state = .searching

        // Paired BLE HID remotes stop advertising; retrieveConnectedPeripherals finds them directly.
        let connected = central.retrieveConnectedPeripherals(withServices: [ATVVUUID.service])
        if let target = preferredPeripheral(from: connected) {
            connect(to: target)
            return
        }

        // Fallback: check peripherals advertising HID service (0x1812) whose name looks like a Google/Chromecast remote.
        let hidConnected = central.retrieveConnectedPeripherals(withServices: [CBUUID(string: "1812")])
        if let target = hidConnected.first(where: { Self.isLikelyChromecastRemote($0.name) }) {
            connect(to: target)
            return
        }

        // Also scan passively for ATVV advertisements in case the remote is actively advertising.
        if !central.isScanning {
            central.scanForPeripherals(withServices: [ATVVUUID.service], options: [
                CBCentralManagerScanOptionAllowDuplicatesKey: false
            ])
        }
    }

    private func preferredPeripheral(from list: [CBPeripheral]) -> CBPeripheral? {
        if let exact = list.first(where: { Self.isLikelyChromecastRemote($0.name) }) {
            return exact
        }
        return list.first
    }

    private static func isLikelyChromecastRemote(_ name: String?) -> Bool {
        guard let lower = name?.lowercased() else { return false }
        return lower.contains("chromecast")
            || lower.contains("google")
            || lower.contains("g9n9n")
            || lower.contains("voice remote")
    }

    private func connect(to target: CBPeripheral) {
        guard let central else { return }
        central.stopScan()
        peripheral = target
        target.delegate = self
        didSubscribeAudio = false
        didSubscribeControl = false
        txChar = nil
        audioChar = nil
        controlChar = nil
        capabilities = nil
        state = .connecting
        central.connect(target, options: nil)
    }

    private func disconnectPeripheral() {
        capsFallbackWorkItem?.cancel()
        capsFallbackWorkItem = nil
        if let p = peripheral {
            p.delegate = nil
            central?.cancelPeripheralConnection(p)
        }
        peripheral = nil
        txChar = nil
        audioChar = nil
        controlChar = nil
        capabilities = nil
        isStreamingAudio = false
        manualSessionActive = false
        v04FrameBuffer.removeAll()
        didSubscribeAudio = false
        didSubscribeControl = false
    }

    // MARK: - ATVV Commands

    private func sendGetCapabilities() {
        guard let peripheral, let txChar else { return }
        // Request ATVV v1.0, supporting 8kHz & 16kHz ADPCM (0x03), PTT & HTT models (0x03)
        let v10Payload = Data([ATVVHostOpcode.getCaps.rawValue, 0x01, 0x00, 0x00, 0x03, 0x03])
        writeCommand(v10Payload, to: txChar, on: peripheral)

        // Fallback to ATVV v0.4 if no CAPS_RESP arrives shortly
        capsFallbackWorkItem?.cancel()
        let fallback = DispatchWorkItem { [weak self] in
            guard let self, self.capabilities == nil,
                  let p = self.peripheral, let tx = self.txChar else { return }
            let v04Payload = Data([ATVVHostOpcode.getCaps.rawValue, 0x00, 0x04, 0x00, 0x03])
            self.writeCommand(v04Payload, to: tx, on: p)
        }
        capsFallbackWorkItem = fallback
        DispatchQueue.main.asyncAfter(deadline: .now() + 0.8, execute: fallback)
    }

    private func sendMicOpen(peripheral: CBPeripheral, characteristic: CBCharacteristic) {
        let codec: UInt8 = capabilities?.selectedCodec ?? 0x02
        let payload: Data
        if capabilities?.isV1OrNewer == true {
            // v1.0: [0x0C, 0x00, codec] (codec 0x02 = 16kHz ADPCM, 0x01 = 8kHz ADPCM)
            payload = Data([ATVVHostOpcode.micOpen.rawValue, 0x00, codec])
        } else {
            // v0.4: [0x0C, codec]
            payload = Data([ATVVHostOpcode.micOpen.rawValue, codec])
        }
        decoder.reset()
        v04FrameBuffer.removeAll()
        writeCommand(payload, to: characteristic, on: peripheral)
    }

    private func sendMicClose() {
        guard let peripheral, let txChar else { return }
        writeCommand(Data([ATVVHostOpcode.micClose.rawValue]), to: txChar, on: peripheral)
    }

    private func writeCommand(_ data: Data, to characteristic: CBCharacteristic, on peripheral: CBPeripheral) {
        let writeType: CBCharacteristicWriteType = characteristic.properties.contains(.writeWithoutResponse)
            ? .withoutResponse
            : .withResponse
        peripheral.writeValue(data, for: characteristic, type: writeType)
    }

    // MARK: - ATVV Parsing

    private func handleControlPacket(_ data: Data) {
        guard let first = data.first, let opcode = ATVVRemoteOpcode(rawValue: first) else {
            return
        }
        switch opcode {
        case .capsResp:
            parseCapabilities(data)
        case .startSearch:
            if !voiceButtonHeld {
                voiceButtonHeld = true
                onVoiceButtonPressed?()
            }
            if enabled, let peripheral, let txChar {
                sendMicOpen(peripheral: peripheral, characteristic: txChar)
            }
        case .audioStart:
            startAudioStream()
        case .audioStop:
            let wasButtonSession = voiceButtonHeld || !manualSessionActive
            manualSessionActive = false
            finishAudioStream(notifyButtonRelease: wasButtonSession)
        case .audioSync:
            handleAudioSync(data)
        case .micOpenError:
            let code = data.count >= 3 ? (UInt16(data[1]) << 8 | UInt16(data[2])) : UInt16(data.dropFirst().first ?? 0)
            lastError = String(format: "遥控器拒绝打开麦克风 (错误码 0x%04X)", code)
            manualSessionActive = false
            finishAudioStream(notifyButtonRelease: voiceButtonHeld)
        }
    }

    private func parseCapabilities(_ data: Data) {
        capsFallbackWorkItem?.cancel()
        capsFallbackWorkItem = nil
        // Typical layout: [0x0B, major, minor, codecs, interaction, frameSizeHi, frameSizeLo, ...]
        let bytes = Array(data)
        guard bytes.count >= 4 else { return }

        let major = bytes[1]
        let minor = bytes[2]
        let codecs = bytes[3]
        let frameSize: Int
        if bytes.count >= 7 {
            let parsed = (Int(bytes[5]) << 8) | Int(bytes[6])
            frameSize = parsed > 0 ? parsed : 120
        } else {
            frameSize = 120
        }

        // Prefer 16 kHz ADPCM (0x02); fall back to 8 kHz (0x01)
        let supports16k = (codecs & 0x02) != 0
        let selectedCodec: UInt8 = supports16k ? 0x02 : 0x01
        let sampleRate = supports16k ? 16000 : 8000

        let caps = ATVVCapabilities(
            majorVersion: major,
            minorVersion: minor,
            frameSize: frameSize,
            selectedCodec: selectedCodec,
            sampleRate: sampleRate
        )
        capabilities = caps
        lastError = nil
        state = .ready(version: caps.versionString, sampleRate: caps.sampleRate)
    }

    private func startAudioStream() {
        let sr = capabilities?.sampleRate ?? 16000
        decoder.reset()
        v04FrameBuffer.removeAll()
        isStreamingAudio = true
        lastError = nil
        state = .streaming(sampleRate: sr)
        onStreamStarted?(sr)
    }

    private func finishAudioStream(notifyButtonRelease: Bool) {
        let wasStreaming = isStreamingAudio
        isStreamingAudio = false
        v04FrameBuffer.removeAll()
        setAudioLevel(0)
        if let caps = capabilities {
            state = .ready(version: caps.versionString, sampleRate: caps.sampleRate)
        }
        if wasStreaming {
            onStreamStopped?()
        }
        if notifyButtonRelease && voiceButtonHeld {
            voiceButtonHeld = false
            onVoiceButtonReleased?()
        }
    }

    private func handleAudioSync(_ data: Data) {
        // Common ATVV AUDIO_SYNC layout: [0x0A, codec/reserved, predHi, predLo, stepIndex]
        // Also handle compact 4-byte variant: [0x0A, predHi, predLo, stepIndex]
        let bytes = Array(data)
        if bytes.count >= 5 {
            let predictor = Int16(bitPattern: (UInt16(bytes[2]) << 8) | UInt16(bytes[3]))
            let stepIndex = bytes[4]
            decoder.sync(predictor: predictor, stepIndex: stepIndex)
        } else if bytes.count == 4 {
            let predictor = Int16(bitPattern: (UInt16(bytes[1]) << 8) | UInt16(bytes[2]))
            let stepIndex = bytes[3]
            decoder.sync(predictor: predictor, stepIndex: stepIndex)
        }
    }

    private func handleAudioPacket(_ data: Data) {
        guard !data.isEmpty else { return }
        if !isStreamingAudio {
            // Some remotes begin sending audio frames immediately without a separate AUDIO_START notify
            startAudioStream()
        }

        let sampleRate = capabilities?.sampleRate ?? 16000
        let adpcmPayload: Data

        if capabilities?.isV1OrNewer == false {
            // ATVV v0.4 frames typically include a 6-byte header per full frame:
            // [frameLenHi, frameLenLo, seq/id, predHi, predLo, stepIndex]
            let frameSize = max(20, capabilities?.frameSize ?? 134)
            v04FrameBuffer.append(data)
            while v04FrameBuffer.count >= frameSize {
                let frame = v04FrameBuffer.prefix(frameSize)
                v04FrameBuffer.removeFirst(frameSize)
                let bytes = Array(frame)
                if bytes.count >= 6 {
                    let predictor = Int16(bitPattern: (UInt16(bytes[3]) << 8) | UInt16(bytes[4]))
                    let stepIndex = bytes[5]
                    decoder.sync(predictor: predictor, stepIndex: stepIndex)
                    emitDecoded(Data(bytes.dropFirst(6)), sampleRate: sampleRate)
                }
            }
            return
        }

        // ATVV v1.0 streams raw packed ADPCM nibbles over AB5E0003 (sync arrives on AB5E0004 via 0x0A)
        adpcmPayload = data
        emitDecoded(adpcmPayload, sampleRate: sampleRate)
    }

    private func emitDecoded(_ adpcmPayload: Data, sampleRate: Int) {
        let samples = decoder.decode(data: adpcmPayload, highNibbleFirst: true, gain: gain)
        guard !samples.isEmpty else { return }

        var sumSquares: Float = 0
        for s in samples { sumSquares += s * s }
        let rms = sqrtf(sumSquares / Float(samples.count))
        setAudioLevel(min(1.0, rms * 2.5))

        onPCMFrames?(samples, sampleRate)
    }

    private func setAudioLevel(_ level: Float) {
        audioLevel = level
        onAudioLevel?(level)
    }
}

// MARK: - CBCentralManagerDelegate

extension ATVVRemoteClient: CBCentralManagerDelegate {
    func centralManagerDidUpdateState(_ central: CBCentralManager) {
        handleCentralState()
    }

    func centralManager(
        _ central: CBCentralManager,
        didDiscover peripheral: CBPeripheral,
        advertisementData: [String: Any],
        rssi RSSI: NSNumber
    ) {
        guard self.peripheral == nil else { return }
        connect(to: peripheral)
    }

    func centralManager(_ central: CBCentralManager, didConnect peripheral: CBPeripheral) {
        guard peripheral === self.peripheral else { return }
        state = .discovering
        peripheral.discoverServices([ATVVUUID.service])
    }

    func centralManager(_ central: CBCentralManager, didFailToConnect peripheral: CBPeripheral, error: Error?) {
        guard peripheral === self.peripheral else { return }
        lastError = error?.localizedDescription
        let shouldReleaseButton = voiceButtonHeld
        voiceButtonHeld = false
        disconnectPeripheral()
        if shouldReleaseButton {
            onVoiceButtonReleased?()
        }
        state = .searching
    }

    func centralManager(_ central: CBCentralManager, didDisconnectPeripheral peripheral: CBPeripheral, error: Error?) {
        guard peripheral === self.peripheral else { return }
        let wasStreaming = isStreamingAudio
        let shouldReleaseButton = voiceButtonHeld
        voiceButtonHeld = false
        disconnectPeripheral()
        if wasStreaming {
            onStreamStopped?()
        }
        if shouldReleaseButton {
            onVoiceButtonReleased?()
        }
        state = enabled ? .searching : .disabled
    }
}

// MARK: - CBPeripheralDelegate

extension ATVVRemoteClient: CBPeripheralDelegate {
    func peripheral(_ peripheral: CBPeripheral, didDiscoverServices error: Error?) {
        guard error == nil, let services = peripheral.services else {
            lastError = error?.localizedDescription ?? "未发现 ATVV 语音服务"
            state = .unavailable(reason: "未检测到 ATVV 语音服务")
            return
        }
        guard let atvv = services.first(where: { $0.uuid == ATVVUUID.service }) else {
            state = .unavailable(reason: "遥控器未暴露 ATVV 服务")
            return
        }
        peripheral.discoverCharacteristics([ATVVUUID.tx, ATVVUUID.audio, ATVVUUID.control], for: atvv)
    }

    func peripheral(
        _ peripheral: CBPeripheral,
        didDiscoverCharacteristicsFor service: CBService,
        error: Error?
    ) {
        guard error == nil, let characteristics = service.characteristics else {
            lastError = error?.localizedDescription ?? "读取 ATVV 特征失败"
            state = .unavailable(reason: "读取 ATVV 特征失败")
            return
        }

        for ch in characteristics {
            switch ch.uuid {
            case ATVVUUID.tx:
                txChar = ch
            case ATVVUUID.audio:
                audioChar = ch
                peripheral.setNotifyValue(true, for: ch)
            case ATVVUUID.control:
                controlChar = ch
                peripheral.setNotifyValue(true, for: ch)
            default:
                break
            }
        }

        guard txChar != nil, audioChar != nil, controlChar != nil else {
            state = .unavailable(reason: "ATVV 特征不完整")
            return
        }
    }

    func peripheral(
        _ peripheral: CBPeripheral,
        didUpdateNotificationStateFor characteristic: CBCharacteristic,
        error: Error?
    ) {
        if let error {
            lastError = error.localizedDescription
            state = .unavailable(reason: "订阅 ATVV 通知失败")
            return
        }
        if characteristic.uuid == ATVVUUID.audio {
            didSubscribeAudio = characteristic.isNotifying
        } else if characteristic.uuid == ATVVUUID.control {
            didSubscribeControl = characteristic.isNotifying
        }
        if didSubscribeAudio && didSubscribeControl {
            sendGetCapabilities()
        }
    }

    func peripheral(
        _ peripheral: CBPeripheral,
        didUpdateValueFor characteristic: CBCharacteristic,
        error: Error?
    ) {
        guard error == nil, let data = characteristic.value else { return }
        if characteristic.uuid == ATVVUUID.control {
            handleControlPacket(data)
        } else if characteristic.uuid == ATVVUUID.audio {
            handleAudioPacket(data)
        }
    }
}
