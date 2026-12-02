import AVFoundation
import CoreAudio
import Foundation

// Device enumeration only reads CoreAudio hardware properties and never prompts. Only
// verbic_audio_start opens the input unit, which is when macOS asks for microphone access.
//
// A session delivers 16 kHz mono Int16 samples. Each frame callback carries a whole number
// of fixed frames (audioFrameSamples) converted from one engine buffer; only the final
// flush during verbic_audio_stop may be shorter. Frame and error callbacks run one at a
// time, in order, on the session's serial queue (not the real-time audio thread). After an
// error callback the session delivers nothing more. verbic_audio_stop returns only when no
// callback is running or will run, and may be called from inside a callback.

public typealias AudioFrameCallback = @convention(c) (UnsafeMutableRawPointer?, UnsafePointer<Int16>?, Int32) -> Void
public typealias AudioFirstCallback = @convention(c) (UnsafeMutableRawPointer?, UInt64) -> Void
public typealias AudioErrorCallback = @convention(c) (UnsafeMutableRawPointer?, UnsafePointer<CChar>?) -> Void

let audioTargetRate = 16_000.0
// 20 ms at 16 kHz.
let audioFrameSamples = 320

enum AudioStartError: Int64 {
    case missingCallback = -1
    case deviceNotFound = -2
    case permissionDenied = -3
    case deviceSelection = -4
    case noInputFormat = -5
    case converter = -6
    case engineStart = -7
}

// MARK: - Devices

struct AudioInputDevice: Equatable {
    let id: AudioDeviceID
    let uid: String
    let name: String
}

private func propertyAddress(_ selector: AudioObjectPropertySelector,
                             _ scope: AudioObjectPropertyScope = kAudioObjectPropertyScopeGlobal) -> AudioObjectPropertyAddress {
    AudioObjectPropertyAddress(mSelector: selector, mScope: scope, mElement: kAudioObjectPropertyElementMain)
}

private func uint32Property(_ object: AudioObjectID, _ selector: AudioObjectPropertySelector) -> UInt32? {
    var address = propertyAddress(selector)
    var value: UInt32 = 0
    var size = UInt32(MemoryLayout<UInt32>.size)
    return AudioObjectGetPropertyData(object, &address, 0, nil, &size, &value) == noErr ? value : nil
}

func stringProperty(_ object: AudioObjectID, _ selector: AudioObjectPropertySelector) -> String? {
    var address = propertyAddress(selector)
    var size = UInt32(MemoryLayout<Unmanaged<CFString>?>.size)
    var value: Unmanaged<CFString>?
    let status = withUnsafeMutablePointer(to: &value) {
        AudioObjectGetPropertyData(object, &address, 0, nil, &size, $0)
    }
    guard status == noErr, let value else { return nil }
    return value.takeRetainedValue() as String
}

private func hasInputStreams(_ device: AudioDeviceID) -> Bool {
    var address = propertyAddress(kAudioDevicePropertyStreams, kAudioObjectPropertyScopeInput)
    var size: UInt32 = 0
    return AudioObjectGetPropertyDataSize(device, &address, 0, nil, &size) == noErr && size > 0
}

func audioDeviceIsAlive(_ device: AudioDeviceID) -> Bool {
    uint32Property(device, kAudioDevicePropertyDeviceIsAlive).map { $0 != 0 } ?? false
}

/// Lists visible, alive devices that have input streams, in CoreAudio order.
func audioInputDevices() -> (status: OSStatus, devices: [AudioInputDevice]) {
    let system = AudioObjectID(kAudioObjectSystemObject)
    var address = propertyAddress(kAudioHardwarePropertyDevices)
    var size: UInt32 = 0
    var status = AudioObjectGetPropertyDataSize(system, &address, 0, nil, &size)
    guard status == noErr else { return (status, []) }
    var ids = [AudioDeviceID](repeating: 0, count: Int(size) / MemoryLayout<AudioDeviceID>.size)
    guard !ids.isEmpty else { return (noErr, []) }
    status = ids.withUnsafeMutableBytes { AudioObjectGetPropertyData(system, &address, 0, nil, &size, $0.baseAddress!) }
    guard status == noErr else { return (status, []) }
    let devices = ids.prefix(Int(size) / MemoryLayout<AudioDeviceID>.size).compactMap { id -> AudioInputDevice? in
        guard hasInputStreams(id), audioDeviceIsAlive(id),
              uint32Property(id, kAudioDevicePropertyIsHidden) ?? 0 == 0,
              let uid = stringProperty(id, kAudioDevicePropertyDeviceUID) else { return nil }
        return AudioInputDevice(id: id, uid: uid, name: stringProperty(id, kAudioObjectPropertyName) ?? uid)
    }
    return (noErr, devices)
}

/// The system default input, only when it is one of the listed input devices.
func defaultAudioInputDevice(in devices: [AudioInputDevice]) -> AudioInputDevice? {
    guard let id = uint32Property(AudioObjectID(kAudioObjectSystemObject), kAudioHardwarePropertyDefaultInputDevice),
          id != kAudioObjectUnknown else { return nil }
    return devices.first { $0.id == id }
}

/// Resolves a device UID, or the default input for nil.
func resolveAudioInputDevice(_ uid: String?) -> AudioInputDevice? {
    let devices = audioInputDevices().devices
    guard let uid else { return defaultAudioInputDevice(in: devices) }
    return devices.first { $0.uid == uid }
}

func audioDevicesJSON() -> String {
    let (status, devices) = audioInputDevices()
    let object: [String: Any] = [
        "status": Int(status),
        "defaultUID": defaultAudioInputDevice(in: devices)?.uid ?? NSNull(),
        "devices": devices.map { ["uid": $0.uid, "name": $0.name] },
    ]
    guard let data = try? JSONSerialization.data(withJSONObject: object, options: [.sortedKeys]) else {
        return "{\"defaultUID\":null,\"devices\":[],\"status\":-1}"
    }
    return String(decoding: data, as: UTF8.self)
}

// MARK: - Conversion

/// Turns engine buffers into 16 kHz mono Int16 frames. Not thread-safe; one per stream.
final class AudioFrameConverter {
    let sourceRate: Double
    let frameLength: Int
    private let inputFormat: AVAudioFormat
    private let outputFormat: AVAudioFormat
    // Nil when the source is already 16 kHz.
    private let converter: AVAudioConverter?
    private var pending: [Int16] = []
    private var finished = false

    init?(sourceRate: Double, frameLength: Int = audioFrameSamples) {
        guard sourceRate > 0, sourceRate.isFinite, frameLength > 0,
              let input = AVAudioFormat(commonFormat: .pcmFormatFloat32, sampleRate: sourceRate, channels: 1, interleaved: false),
              let output = AVAudioFormat(commonFormat: .pcmFormatFloat32, sampleRate: audioTargetRate, channels: 1, interleaved: false)
        else { return nil }
        self.sourceRate = sourceRate
        self.frameLength = frameLength
        inputFormat = input
        outputFormat = output
        if sourceRate == audioTargetRate {
            converter = nil
        } else {
            guard let converter = AVAudioConverter(from: input, to: output) else { return nil }
            converter.sampleRateConverterQuality = AVAudioQuality.max.rawValue
            self.converter = converter
        }
    }

    /// Converts mono samples and returns whole frames only; the remainder waits for more input.
    func process(_ mono: [Float]) -> [Int16] {
        guard !finished else { return [] }
        pending.append(contentsOf: resample(mono, endOfStream: false).map(Self.quantize))
        let count = pending.count - pending.count % frameLength
        defer { pending.removeFirst(count) }
        return Array(pending.prefix(count))
    }

    /// Drains the resampler and returns everything left, including a final partial frame.
    func finish() -> [Int16] {
        guard !finished else { return [] }
        finished = true
        pending.append(contentsOf: resample([], endOfStream: true).map(Self.quantize))
        defer { pending.removeAll() }
        return pending
    }

    private func resample(_ mono: [Float], endOfStream: Bool) -> [Float] {
        guard let converter else { return mono }
        var input: AVAudioPCMBuffer?
        if !mono.isEmpty {
            guard let buffer = AVAudioPCMBuffer(pcmFormat: inputFormat, frameCapacity: AVAudioFrameCount(mono.count)) else { return [] }
            buffer.frameLength = AVAudioFrameCount(mono.count)
            mono.withUnsafeBufferPointer { buffer.floatChannelData![0].update(from: $0.baseAddress!, count: mono.count) }
            input = buffer
        }
        guard input != nil || endOfStream else { return [] }
        let capacity = AVAudioFrameCount(Double(mono.count) * audioTargetRate / sourceRate) + 1024
        var output: [Float] = []
        var supplied = false
        while let buffer = AVAudioPCMBuffer(pcmFormat: outputFormat, frameCapacity: capacity) {
            var error: NSError?
            let status = converter.convert(to: buffer, error: &error) { _, inputStatus in
                if !supplied, let input {
                    supplied = true
                    inputStatus.pointee = .haveData
                    return input
                }
                inputStatus.pointee = endOfStream ? .endOfStream : .noDataNow
                return nil
            }
            if buffer.frameLength > 0 {
                output.append(contentsOf: UnsafeBufferPointer(start: buffer.floatChannelData![0], count: Int(buffer.frameLength)))
            }
            // .haveData means the output buffer filled up and more may follow.
            if status != .haveData { break }
        }
        return output
    }

    /// Same clamping and scaling as the managed AudioSampleBuffer (round half to even).
    static func quantize(_ sample: Float) -> Int16 {
        guard !sample.isNaN else { return 0 }
        let value = min(max(sample, -1), 1)
        return Int16((value * (value < 0 ? 32768 : 32767)).rounded(.toNearestOrEven))
    }

    /// Averages the first two channels, like the Windows stereo-to-mono step; further
    /// channels are ignored. Returns nil for formats other than Float32.
    static func downmix(_ buffer: AVAudioPCMBuffer) -> [Float]? {
        let frames = Int(buffer.frameLength)
        let channels = Int(buffer.format.channelCount)
        guard buffer.format.commonFormat == .pcmFormatFloat32, channels > 0, let data = buffer.floatChannelData else { return nil }
        if buffer.format.isInterleaved {
            let samples = UnsafePointer(data[0])
            if channels == 1 { return Array(UnsafeBufferPointer(start: samples, count: frames)) }
            return (0..<frames).map { (samples[$0 * channels] + samples[$0 * channels + 1]) * 0.5 }
        }
        return downmix((0..<channels).map { UnsafePointer(data[$0]) }, frameCount: frames)
    }

    static func downmix(_ channels: [UnsafePointer<Float>], frameCount: Int) -> [Float] {
        guard let first = channels.first else { return [] }
        guard channels.count > 1 else { return Array(UnsafeBufferPointer(start: first, count: frameCount)) }
        let second = channels[1]
        return (0..<frameCount).map { (first[$0] + second[$0]) * 0.5 }
    }
}

// MARK: - Property listeners

// The block API bridges a Swift closure into a new block on every call, so removal never
// matches the registration. A fixed C proc with an integer token matches exactly, and the
// token stays harmless if CoreAudio delivers a notification while removal is in progress.
private let audioPropertyListenerProc: AudioObjectPropertyListenerProc = { object, _, _, context in
    AudioPropertyListener.fire(token: UInt(bitPattern: context), object: object)
    return noErr
}

final class AudioPropertyListener: @unchecked Sendable {
    private static let lock = NSLock()
    private static var handlers: [UInt: (AudioObjectID) -> Void] = [:]
    private static var nextToken: UInt = 1

    let object: AudioObjectID
    private let selector: AudioObjectPropertySelector
    private let scope: AudioObjectPropertyScope
    private let token: UInt
    private var registered = true

    /// Registers the handler, which runs on a CoreAudio notification thread; nil if CoreAudio refuses.
    init?(object: AudioObjectID, selector: AudioObjectPropertySelector,
          scope: AudioObjectPropertyScope = kAudioObjectPropertyScopeGlobal,
          handler: @escaping (AudioObjectID) -> Void) {
        Self.lock.lock()
        token = Self.nextToken
        Self.nextToken += 1
        Self.handlers[token] = handler
        Self.lock.unlock()
        self.object = object
        self.selector = selector
        self.scope = scope
        var address = propertyAddress(selector, scope)
        guard AudioObjectAddPropertyListener(object, &address, audioPropertyListenerProc,
                                             UnsafeMutableRawPointer(bitPattern: token)) == noErr else {
            registered = false
            Self.drop(token)
            return nil
        }
    }

    deinit { remove() }

    /// Unregisters; later notifications are ignored. Call from one thread at a time.
    func remove() {
        guard registered else { return }
        registered = false
        var address = propertyAddress(selector, scope)
        AudioObjectRemovePropertyListener(object, &address, audioPropertyListenerProc, UnsafeMutableRawPointer(bitPattern: token))
        Self.drop(token)
    }

    fileprivate static func fire(token: UInt, object: AudioObjectID) {
        lock.lock()
        let handler = handlers[token]
        lock.unlock()
        handler?(object)
    }

    private static func drop(_ token: UInt) {
        lock.lock(); defer { lock.unlock() }
        handlers[token] = nil
    }
}

// MARK: - Sessions

final class AudioSession: @unchecked Sendable {
    private enum State { case running, failed, stopped }
    private static let queueKey = DispatchSpecificKey<ObjectIdentifier>()

    private let queue = DispatchQueue(label: "com.verbic.native.audio")
    private let engine = AVAudioEngine()
    private let device: AudioInputDevice
    private let frameCallback: AudioFrameCallback
    private let errorCallback: AudioErrorCallback
    private let firstCallback: AudioFirstCallback?
    private var deliveredFirst = false
    private let context: UInt
    // Everything below is used on `queue` only.
    private var converter: AudioFrameConverter?
    private var state = State.running
    private var engineActive = false
    private var configurationObserver: NSObjectProtocol?
    private var aliveListener: AudioPropertyListener?

    init(device: AudioInputDevice, frame: @escaping AudioFrameCallback, error: @escaping AudioErrorCallback, context: UnsafeMutableRawPointer?, first: AudioFirstCallback? = nil) {
        self.device = device
        frameCallback = frame
        errorCallback = error
        firstCallback = first
        self.context = UInt(bitPattern: context)
        queue.setSpecific(key: Self.queueKey, value: ObjectIdentifier(self))
    }

    /// Returns 0, or an AudioStartError code after releasing everything it set up.
    func start() -> Int64 {
        queue.sync { () -> Int64 in
            let input = engine.inputNode
            guard let unit = input.audioUnit else { return AudioStartError.deviceSelection.rawValue }
            // Pin the device, including the default one, so a later default change does not move the recording.
            var id = device.id
            guard AudioUnitSetProperty(unit, kAudioOutputUnitProperty_CurrentDevice, kAudioUnitScope_Global, 0,
                                       &id, UInt32(MemoryLayout<AudioDeviceID>.size)) == noErr
            else { return AudioStartError.deviceSelection.rawValue }
            let format = input.outputFormat(forBus: 0)
            guard format.sampleRate > 0, format.channelCount > 0 else { return AudioStartError.noInputFormat.rawValue }
            guard let converter = AudioFrameConverter(sourceRate: format.sampleRate) else { return AudioStartError.converter.rawValue }
            self.converter = converter

            // The engine may round the requested 50 ms up to its minimum buffer duration.
            input.installTap(onBus: 0, bufferSize: AVAudioFrameCount(format.sampleRate / 20), format: nil) { [weak self] buffer, _ in
                guard let self else { return }
                // Copy out of the engine buffer on the tap thread; convert and call back on the queue.
                let receivedAt = DispatchTime.now().uptimeNanoseconds
                let mono = AudioFrameConverter.downmix(buffer)
                let rate = buffer.format.sampleRate
                self.queue.async { self.receive(mono, rate: rate, receivedAt: receivedAt) }
            }
            engineActive = true
            observe()
            engine.prepare()
            do { try engine.start() } catch {
                stopEngine()
                state = .stopped
                return AudioStartError.engineStart.rawValue
            }
            return 0
        }
    }

    func stop() {
        if DispatchQueue.getSpecific(key: Self.queueKey) == ObjectIdentifier(self) { finish() } else { queue.sync { finish() } }
    }

    private func finish() {
        stopEngine()
        if state == .running, let converter { deliver(converter.finish()) }
        state = .stopped
    }

    private func receive(_ mono: [Float]?, rate: Double, receivedAt: UInt64) {
        guard state == .running else { return }
        guard let mono else { fail("The microphone delivered an unsupported sample format."); return }
        if converter?.sourceRate != rate { converter = AudioFrameConverter(sourceRate: rate) }
        guard let converter else { fail("The audio converter could not be created."); return }
        if !mono.isEmpty && !deliveredFirst {
            deliveredFirst = true
            firstCallback?(UnsafeMutableRawPointer(bitPattern: context), DispatchTime.now().uptimeNanoseconds - receivedAt)
        }
        deliver(converter.process(mono))
    }

    private func deliver(_ samples: [Int16]) {
        guard !samples.isEmpty else { return }
        samples.withUnsafeBufferPointer {
            frameCallback(UnsafeMutableRawPointer(bitPattern: context), $0.baseAddress, Int32($0.count))
        }
    }

    private func fail(_ message: String) {
        guard state == .running else { return }
        state = .failed
        stopEngine()
        message.withCString { errorCallback(UnsafeMutableRawPointer(bitPattern: context), $0) }
    }

    private func observe() {
        // The engine stops itself and posts this when the device's format or availability changes.
        configurationObserver = NotificationCenter.default.addObserver(
            forName: .AVAudioEngineConfigurationChange, object: engine, queue: nil
        ) { [weak self] _ in
            guard let self else { return }
            self.queue.async {
                if !self.engine.isRunning { self.fail("The microphone configuration changed and recording stopped.") }
            }
        }
        // A non-default device can disappear without an engine notification.
        aliveListener = AudioPropertyListener(object: device.id, selector: kAudioDevicePropertyDeviceIsAlive) { [weak self] _ in
            guard let self, !audioDeviceIsAlive(self.device.id) else { return }
            self.queue.async { self.fail("The microphone was disconnected.") }
        }
    }

    private func stopEngine() {
        guard engineActive else { return }
        engineActive = false
        engine.inputNode.removeTap(onBus: 0)
        engine.stop()
        if let configurationObserver { NotificationCenter.default.removeObserver(configurationObserver) }
        configurationObserver = nil
        aliveListener?.remove()
        aliveListener = nil
    }
}

final class AudioSessions: @unchecked Sendable {
    static let shared = AudioSessions()
    private let lock = NSLock()
    private var sessions: [Int64: AudioSession] = [:]
    private var nextHandle: Int64 = 1

    func add(_ session: AudioSession) -> Int64 {
        lock.lock(); defer { lock.unlock() }
        let handle = nextHandle
        nextHandle += 1
        sessions[handle] = session
        return handle
    }

    func remove(_ handle: Int64) -> AudioSession? {
        lock.lock(); defer { lock.unlock() }
        return sessions.removeValue(forKey: handle)
    }
}

// MARK: - Exports

/// Returns JSON {"status": OSStatus, "defaultUID": string|null, "devices": [{"uid", "name"}]}
/// as a malloc'd UTF-8 string for verbic_free. Never prompts for microphone access.
@_cdecl("verbic_audio_devices")
public func verbic_audio_devices() -> UnsafeMutablePointer<CChar>? {
    makeCString(audioDevicesJSON())
}

/// Starts capturing from the device with the given UID, or the default input for NULL.
/// Returns a handle (> 0) or a negative code: -1 missing callback, -2 device not found,
/// -3 access denied or restricted, -4 device selection failed, -5 no input format,
/// -6 converter failed, -7 engine start failed. The first start may show the system prompt.
@_cdecl("verbic_audio_start")
public func verbic_audio_start(_ deviceUID: UnsafePointer<CChar>?, _ frame: AudioFrameCallback?,
                               _ error: AudioErrorCallback?, _ context: UnsafeMutableRawPointer?, _ first: AudioFirstCallback? = nil) -> Int64 {
    guard let frame, let error else { return AudioStartError.missingCallback.rawValue }
    guard let device = resolveAudioInputDevice(readCString(deviceUID)) else { return AudioStartError.deviceNotFound.rawValue }
    switch AVCaptureDevice.authorizationStatus(for: .audio) {
    case .denied, .restricted: return AudioStartError.permissionDenied.rawValue
    default: break
    }
    let session = AudioSession(device: device, frame: frame, error: error, context: context, first: first)
    let result = session.start()
    return result == 0 ? AudioSessions.shared.add(session) : result
}

/// Stops a session, delivering the last partial frame first unless it failed. Once it returns
/// no callback is running or will run, so the caller may release its context. Returns 0, or
/// -1 for an unknown handle.
@_cdecl("verbic_audio_stop")
public func verbic_audio_stop(_ handle: Int64) -> Int32 {
    guard let session = AudioSessions.shared.remove(handle) else { return -1 }
    session.stop()
    return 0
}
