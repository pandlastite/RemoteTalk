import CoreAudio
import Foundation
import os

struct AudioDeviceDescriptor: Equatable {
    let deviceID: AudioDeviceID
    let uid: String
    let name: String
    let inputChannels: Int
    let outputChannels: Int
    let transportType: UInt32
    let sampleRate: Double

    var isRemoteTalkMic: Bool {
        uid == VirtualAudioRouter.preferredDriverUID
    }

    var canLoopback: Bool {
        inputChannels > 0 && outputChannels > 0
    }
}

/// Real-time-safe SPSC ring buffer for Float32 mono audio pushed from Main Thread and consumed in CoreAudio IOProc.
private final class FloatRingBuffer {
    private let capacity: Int
    private let mask: Int
    private let storage: UnsafeMutablePointer<Float>
    private let lock: UnsafeMutablePointer<os_unfair_lock>
    private var writeIndex: Int = 0
    private var readIndex: Int = 0

    init(capacityPowerOfTwo: Int = 65536) {
        precondition(capacityPowerOfTwo > 0 && (capacityPowerOfTwo & (capacityPowerOfTwo - 1)) == 0)
        capacity = capacityPowerOfTwo
        mask = capacityPowerOfTwo - 1
        storage = .allocate(capacity: capacityPowerOfTwo)
        storage.initialize(repeating: 0, count: capacityPowerOfTwo)
        lock = .allocate(capacity: 1)
        lock.initialize(to: os_unfair_lock())
    }

    deinit {
        lock.deinitialize(count: 1)
        lock.deallocate()
        storage.deinitialize(count: capacity)
        storage.deallocate()
    }

    func reset() {
        os_unfair_lock_lock(lock)
        defer { os_unfair_lock_unlock(lock) }
        readIndex = writeIndex
    }

    func write(_ samples: [Float]) {
        guard !samples.isEmpty else { return }
        let slice = samples.count > capacity ? Array(samples.suffix(capacity)) : samples
        let count = slice.count

        os_unfair_lock_lock(lock)
        defer { os_unfair_lock_unlock(lock) }

        var w = writeIndex
        let freeSpace = capacity - (w - readIndex)
        if count > freeSpace {
            // Drop oldest samples on overflow rather than stalling the main thread.
            readIndex = w - (capacity - count)
        }
        for s in slice {
            storage[w & mask] = s
            w &+= 1
        }
        writeIndex = w
    }

    func read(into outBuffer: UnsafeMutablePointer<Float>, count: Int) -> Int {
        // Non-blocking try-lock keeps CoreAudio's real-time IO thread free from priority inversion.
        guard os_unfair_lock_trylock(lock) else { return 0 }
        defer { os_unfair_lock_unlock(lock) }

        let available = writeIndex - readIndex
        let toRead = min(available, count)
        var r = readIndex
        for i in 0..<toRead {
            outBuffer[i] = storage[r & mask]
            r &+= 1
        }
        readIndex = r
        return toRead
    }
}

/// Routes decoded ATVV mono Float32 PCM audio into RemoteTalk Mic.
final class VirtualAudioRouter {
    static let preferredDriverUID = "com.hungerg.remotetalk.mic.v1"
    static let installedDriverPath = "/Library/Audio/Plug-Ins/HAL/RemoteTalkMic.driver"

    private let ringBuffer = FloatRingBuffer(capacityPowerOfTwo: 65536)
    private var activeDeviceID: AudioDeviceID = kAudioObjectUnknown
    private var ioProcID: AudioDeviceIOProcID?
    private var activeSampleRate: Double = 48000.0
    private var isIOStarted = false

    private var resamplePhase: Double = 0
    private var lastInputSample: Float = 0

    private var savedDefaultInputDeviceID: AudioDeviceID = kAudioObjectUnknown
    private var didSwitchDefaultInput = false
    private static let savedDefaultInputUIDKey = "remoteMicSavedDefaultInputUID"
    private let scratchBuffer: UnsafeMutablePointer<Float>
    private let scratchCapacity = 8192

    var autoSwitchDefaultInput = true

    var isDriverInstalledOnDisk: Bool {
        FileManager.default.fileExists(atPath: Self.installedDriverPath)
    }

    var activeDevice: AudioDeviceDescriptor? {
        Self.allAudioDevices().first { $0.canLoopback && $0.isRemoteTalkMic }
    }

    init() {
        scratchBuffer = .allocate(capacity: scratchCapacity)
        scratchBuffer.initialize(repeating: 0, count: scratchCapacity)
    }

    deinit {
        stopStream()
        scratchBuffer.deinitialize(count: scratchCapacity)
        scratchBuffer.deallocate()
    }

    func startStream() -> Bool {
        if isIOStarted { return true }
        guard let target = activeDevice else { return false }

        if autoSwitchDefaultInput {
            switchSystemDefaultInput(to: target.deviceID)
        }

        ringBuffer.reset()
        resamplePhase = 0
        lastInputSample = 0
        activeDeviceID = target.deviceID
        activeSampleRate = target.sampleRate > 0 ? target.sampleRate : 48000.0

        var procID: AudioDeviceIOProcID?
        let refCon = Unmanaged.passUnretained(self).toOpaque()
        let createStatus = AudioDeviceCreateIOProcID(
            activeDeviceID,
            audioRouterIOProc,
            refCon,
            &procID
        )
        guard createStatus == noErr, let procID else {
            restoreSystemDefaultInput()
            activeDeviceID = kAudioObjectUnknown
            return false
        }

        ioProcID = procID
        let startStatus = AudioDeviceStart(activeDeviceID, procID)
        guard startStatus == noErr else {
            AudioDeviceDestroyIOProcID(activeDeviceID, procID)
            ioProcID = nil
            activeDeviceID = kAudioObjectUnknown
            restoreSystemDefaultInput()
            return false
        }

        isIOStarted = true
        return true
    }

    func stopStream() {
        if isIOStarted, activeDeviceID != kAudioObjectUnknown, let procID = ioProcID {
            AudioDeviceStop(activeDeviceID, procID)
            AudioDeviceDestroyIOProcID(activeDeviceID, procID)
        }
        ioProcID = nil
        activeDeviceID = kAudioObjectUnknown
        isIOStarted = false
        ringBuffer.reset()
        restoreSystemDefaultInput()
    }

    func pushMonoPCM(_ samples: [Float], inputSampleRate: Int) {
        guard !samples.isEmpty else { return }
        if !isIOStarted {
            _ = startStream()
        }
        guard isIOStarted else { return }

        let srcRate = Double(max(1, inputSampleRate))
        let dstRate = activeSampleRate
        if abs(srcRate - dstRate) < 1.0 {
            ringBuffer.write(samples)
            return
        }

        // Linear resampling from ATVV 16kHz/8kHz to device nominal sample rate
        let step = srcRate / dstRate
        var resampled = [Float]()
        resampled.reserveCapacity(Int(Double(samples.count) / step) + 2)

        let count = samples.count
        var pos = resamplePhase
        while pos < Double(count) {
            let idx = min(Int(pos), count - 1)
            let frac = Float(pos - Double(idx))
            let s0 = idx == 0 ? lastInputSample : samples[idx - 1]
            let s1 = samples[idx]
            resampled.append(s0 + (s1 - s0) * frac)
            pos += step
        }
        resamplePhase = pos - Double(count)
        lastInputSample = samples[count - 1]
        ringBuffer.write(resampled)
    }

    // MARK: - CoreAudio IO Callback

    fileprivate func render(outOutputData: UnsafeMutablePointer<AudioBufferList>?) {
        guard let outOutputData else { return }
        let buffers = UnsafeMutableAudioBufferListPointer(outOutputData)
        guard !buffers.isEmpty else { return }

        let first = buffers[0]
        let channels = max(1, Int(first.mNumberChannels))
        let totalSamples = Int(first.mDataByteSize) / MemoryLayout<Float>.size
        let frameCount = buffers.count == 1 ? (totalSamples / channels) : totalSamples
        let readCount = min(frameCount, scratchCapacity)
        let got = ringBuffer.read(into: scratchBuffer, count: readCount)
        if got < readCount {
            scratchBuffer.advanced(by: got).initialize(repeating: 0, count: readCount - got)
        }

        if buffers.count == 1 {
            // Interleaved buffer
            guard let ptr = first.mData?.assumingMemoryBound(to: Float.self) else { return }
            for f in 0..<frameCount {
                let sample = f < readCount ? scratchBuffer[f] : 0
                let base = f * channels
                for c in 0..<channels {
                    ptr[base + c] = sample
                }
            }
        } else {
            // Non-interleaved buffers
            for buffer in buffers {
                guard let ptr = buffer.mData?.assumingMemoryBound(to: Float.self) else { continue }
                let chFrames = Int(buffer.mDataByteSize) / MemoryLayout<Float>.size
                let copyCount = min(chFrames, readCount)
                for f in 0..<copyCount {
                    ptr[f] = scratchBuffer[f]
                }
                if copyCount < chFrames {
                    ptr.advanced(by: copyCount).initialize(repeating: 0, count: chFrames - copyCount)
                }
            }
        }
    }

    // MARK: - Default Input Switching

    /// If macOS rebooted or RemoteTalk exited while RemoteTalk Mic was temporarily selected as default input,
    /// restore the saved original microphone (or fall back to the built-in microphone).
    func recoverDefaultInputIfStuck() {
        guard autoSwitchDefaultInput, !isIOStarted else { return }
        let currentID = Self.defaultInputDeviceID()
        let currentUID = Self.stringProperty(currentID, selector: kAudioDevicePropertyDeviceUID)
        guard currentUID == Self.preferredDriverUID else { return }
        restoreToSavedOrBuiltInInput()
    }

    private func switchSystemDefaultInput(to deviceID: AudioDeviceID) {
        let current = Self.defaultInputDeviceID()
        guard current != deviceID else { return }
        if !didSwitchDefaultInput {
            savedDefaultInputDeviceID = current
            if let uid = Self.stringProperty(current, selector: kAudioDevicePropertyDeviceUID),
               uid != Self.preferredDriverUID {
                UserDefaults.standard.set(uid, forKey: Self.savedDefaultInputUIDKey)
            }
        }
        if Self.setDefaultInputDeviceID(deviceID) {
            didSwitchDefaultInput = true
        }
    }

    private func restoreSystemDefaultInput() {
        guard didSwitchDefaultInput else { return }
        didSwitchDefaultInput = false
        restoreToSavedOrBuiltInInput()
    }

    private func restoreToSavedOrBuiltInInput() {
        let devices = Self.allAudioDevices()
        let savedUID = UserDefaults.standard.string(forKey: Self.savedDefaultInputUIDKey)

        if savedDefaultInputDeviceID != kAudioObjectUnknown,
           let match = devices.first(where: { $0.deviceID == savedDefaultInputDeviceID && $0.inputChannels > 0 && !$0.isRemoteTalkMic }) {
            _ = Self.setDefaultInputDeviceID(match.deviceID)
        } else if let savedUID,
                  let match = devices.first(where: { $0.uid == savedUID && $0.inputChannels > 0 && !$0.isRemoteTalkMic }) {
            _ = Self.setDefaultInputDeviceID(match.deviceID)
        } else if let builtIn = devices.first(where: { $0.uid == "BuiltInMicrophoneDevice" && $0.inputChannels > 0 }) {
            _ = Self.setDefaultInputDeviceID(builtIn.deviceID)
        } else if let fallback = devices.first(where: { $0.transportType == kAudioDeviceTransportTypeBuiltIn && $0.inputChannels > 0 }) {
            _ = Self.setDefaultInputDeviceID(fallback.deviceID)
        }
        savedDefaultInputDeviceID = kAudioObjectUnknown
    }

    static func defaultInputDeviceID() -> AudioDeviceID {
        var deviceID = AudioDeviceID(kAudioObjectUnknown)
        var size = UInt32(MemoryLayout<AudioDeviceID>.size)
        var address = AudioObjectPropertyAddress(
            mSelector: kAudioHardwarePropertyDefaultInputDevice,
            mScope: kAudioObjectPropertyScopeGlobal,
            mElement: kAudioObjectPropertyElementMain
        )
        _ = AudioObjectGetPropertyData(AudioObjectID(kAudioObjectSystemObject), &address, 0, nil, &size, &deviceID)
        return deviceID
    }

    @discardableResult
    static func setDefaultInputDeviceID(_ deviceID: AudioDeviceID) -> Bool {
        var mutableID = deviceID
        let size = UInt32(MemoryLayout<AudioDeviceID>.size)
        var address = AudioObjectPropertyAddress(
            mSelector: kAudioHardwarePropertyDefaultInputDevice,
            mScope: kAudioObjectPropertyScopeGlobal,
            mElement: kAudioObjectPropertyElementMain
        )
        return AudioObjectSetPropertyData(
            AudioObjectID(kAudioObjectSystemObject),
            &address,
            0,
            nil,
            size,
            &mutableID
        ) == noErr
    }

    // MARK: - Device Enumeration

    static func allAudioDevices() -> [AudioDeviceDescriptor] {
        var address = AudioObjectPropertyAddress(
            mSelector: kAudioHardwarePropertyDevices,
            mScope: kAudioObjectPropertyScopeGlobal,
            mElement: kAudioObjectPropertyElementMain
        )
        var dataSize: UInt32 = 0
        guard AudioObjectGetPropertyDataSize(AudioObjectID(kAudioObjectSystemObject), &address, 0, nil, &dataSize) == noErr,
              dataSize > 0 else {
            return []
        }

        let count = Int(dataSize) / MemoryLayout<AudioDeviceID>.size
        var ids = [AudioDeviceID](repeating: 0, count: count)
        guard AudioObjectGetPropertyData(AudioObjectID(kAudioObjectSystemObject), &address, 0, nil, &dataSize, &ids) == noErr else {
            return []
        }

        return ids.compactMap { id -> AudioDeviceDescriptor? in
            guard let uid = stringProperty(id, selector: kAudioDevicePropertyDeviceUID),
                  let name = stringProperty(id, selector: kAudioObjectPropertyName) else {
                return nil
            }
            let transport = uint32Property(id, selector: kAudioDevicePropertyTransportType) ?? 0
            let sampleRate = doubleProperty(id, selector: kAudioDevicePropertyNominalSampleRate) ?? 48000.0
            let inCh = channelCount(id, scope: kAudioDevicePropertyScopeInput)
            let outCh = channelCount(id, scope: kAudioDevicePropertyScopeOutput)
            return AudioDeviceDescriptor(
                deviceID: id,
                uid: uid,
                name: name,
                inputChannels: inCh,
                outputChannels: outCh,
                transportType: transport,
                sampleRate: sampleRate
            )
        }
    }

    private static func stringProperty(_ deviceID: AudioDeviceID, selector: AudioObjectPropertySelector) -> String? {
        var address = AudioObjectPropertyAddress(
            mSelector: selector,
            mScope: kAudioObjectPropertyScopeGlobal,
            mElement: kAudioObjectPropertyElementMain
        )
        var cfStr: Unmanaged<CFString>?
        var size = UInt32(MemoryLayout<Unmanaged<CFString>?>.size)
        guard AudioObjectGetPropertyData(deviceID, &address, 0, nil, &size, &cfStr) == noErr,
              let value = cfStr?.takeRetainedValue() else {
            return nil
        }
        return value as String
    }

    private static func uint32Property(_ deviceID: AudioDeviceID, selector: AudioObjectPropertySelector) -> UInt32? {
        var address = AudioObjectPropertyAddress(
            mSelector: selector,
            mScope: kAudioObjectPropertyScopeGlobal,
            mElement: kAudioObjectPropertyElementMain
        )
        var value: UInt32 = 0
        var size = UInt32(MemoryLayout<UInt32>.size)
        guard AudioObjectGetPropertyData(deviceID, &address, 0, nil, &size, &value) == noErr else {
            return nil
        }
        return value
    }

    private static func doubleProperty(_ deviceID: AudioDeviceID, selector: AudioObjectPropertySelector) -> Double? {
        var address = AudioObjectPropertyAddress(
            mSelector: selector,
            mScope: kAudioObjectPropertyScopeGlobal,
            mElement: kAudioObjectPropertyElementMain
        )
        var value: Double = 0
        var size = UInt32(MemoryLayout<Double>.size)
        guard AudioObjectGetPropertyData(deviceID, &address, 0, nil, &size, &value) == noErr else {
            return nil
        }
        return value
    }

    private static func channelCount(_ deviceID: AudioDeviceID, scope: AudioObjectPropertyScope) -> Int {
        var address = AudioObjectPropertyAddress(
            mSelector: kAudioDevicePropertyStreamConfiguration,
            mScope: scope,
            mElement: kAudioObjectPropertyElementMain
        )
        var size: UInt32 = 0
        guard AudioObjectGetPropertyDataSize(deviceID, &address, 0, nil, &size) == noErr, size > 0 else {
            return 0
        }
        let raw = UnsafeMutableRawPointer.allocate(byteCount: Int(size), alignment: MemoryLayout<AudioBufferList>.alignment)
        defer { raw.deallocate() }
        guard AudioObjectGetPropertyData(deviceID, &address, 0, nil, &size, raw) == noErr else {
            return 0
        }
        let list = UnsafeMutableAudioBufferListPointer(raw.assumingMemoryBound(to: AudioBufferList.self))
        return list.reduce(0) { $0 + Int($1.mNumberChannels) }
    }
}

private func audioRouterIOProc(
    inDevice: AudioObjectID,
    inNow: UnsafePointer<AudioTimeStamp>,
    inInputData: UnsafePointer<AudioBufferList>,
    inInputTime: UnsafePointer<AudioTimeStamp>,
    outOutputData: UnsafeMutablePointer<AudioBufferList>,
    inOutputTime: UnsafePointer<AudioTimeStamp>,
    inClientData: UnsafeMutableRawPointer?
) -> OSStatus {
    guard let inClientData else { return noErr }
    let router = Unmanaged<VirtualAudioRouter>.fromOpaque(inClientData).takeUnretainedValue()
    router.render(outOutputData: outOutputData)
    return noErr
}
