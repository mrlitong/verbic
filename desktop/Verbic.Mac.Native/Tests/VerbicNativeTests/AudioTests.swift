import AVFoundation
import CoreAudio
import XCTest
@testable import VerbicNative

private let ignoreFrames: AudioFrameCallback = { _, _, _ in }
private let ignoreErrors: AudioErrorCallback = { _, _ in }

private func sine(rate: Double, seconds: Double, frequency: Double = 440, amplitude: Float = 0.5) -> [Float] {
    (0..<Int(rate * seconds)).map { amplitude * Float(sin(2 * Double.pi * frequency * Double($0) / rate)) }
}

// Feeds the signal in irregular chunk sizes and returns every emitted callback payload.
private func convert(_ signal: [Float], rate: Double, frameLength: Int = audioFrameSamples,
                     chunks: [Int] = [1, 333, 1024, 4799, 17, 960]) throws -> (frames: [[Int16]], tail: [Int16]) {
    let converter = try XCTUnwrap(AudioFrameConverter(sourceRate: rate, frameLength: frameLength))
    var frames: [[Int16]] = []
    var position = 0, index = 0
    while position < signal.count {
        let size = min(chunks[index % chunks.count], signal.count - position)
        frames.append(converter.process(Array(signal[position..<position + size])))
        position += size
        index += 1
    }
    return (frames, converter.finish())
}

private func rms(_ samples: ArraySlice<Int16>) -> Double {
    (samples.reduce(0.0) { $0 + Double($1) * Double($1) } / Double(samples.count)).squareRoot()
}

private func makeBuffer(channels: [[Float]], interleaved: Bool) throws -> AVAudioPCMBuffer {
    // More than two channels need an explicit layout.
    let layout = try XCTUnwrap(AVAudioChannelLayout(layoutTag: kAudioChannelLayoutTag_DiscreteInOrder | UInt32(channels.count)))
    let format = AVAudioFormat(commonFormat: .pcmFormatFloat32, sampleRate: 48_000, interleaved: interleaved, channelLayout: layout)
    let frames = channels[0].count
    let buffer = try XCTUnwrap(AVAudioPCMBuffer(pcmFormat: format, frameCapacity: AVAudioFrameCount(frames)))
    buffer.frameLength = AVAudioFrameCount(frames)
    let data = try XCTUnwrap(buffer.floatChannelData)
    for (channel, samples) in channels.enumerated() {
        for (frame, value) in samples.enumerated() {
            if interleaved { data[0][frame * channels.count + channel] = value } else { data[channel][frame] = value }
        }
    }
    return buffer
}

// Synthetic signals and private aggregate devices only: nothing here opens an input unit or asks for microphone access.
final class AudioTests: XCTestCase {
    func testQuantizeMatchesManagedSampleBuffer() {
        XCTAssertEqual([-2, -0.5, 0, 0.5, 2].map(AudioFrameConverter.quantize), [-32768, -16384, 0, 16384, 32767])
        XCTAssertEqual(AudioFrameConverter.quantize(.nan), 0)
        XCTAssertEqual(AudioFrameConverter.quantize(-.infinity), -32768)
        // C# Math.Round rounds half to even.
        XCTAssertEqual(AudioFrameConverter.quantize(0.5 / 32767), 0)
        XCTAssertEqual(AudioFrameConverter.quantize(1.5 / 32767), 2)
        XCTAssertEqual(AudioFrameConverter.quantize(-2.5 / 32768), -2)
    }

    func testDownmixAveragesFirstTwoChannels() throws {
        let left: [Float] = [0.2, -0.4, 1, 0.5], right: [Float] = [0.4, 0.4, -1, 0.5], third: [Float] = [1, 1, 1, 1]
        let expected: [Float] = [0.3, 0, 0, 0.5]
        for interleaved in [false, true] {
            XCTAssertEqual(try XCTUnwrap(AudioFrameConverter.downmix(makeBuffer(channels: [left], interleaved: interleaved))), left)
            let stereo = try XCTUnwrap(AudioFrameConverter.downmix(makeBuffer(channels: [left, right], interleaved: interleaved)))
            let multi = try XCTUnwrap(AudioFrameConverter.downmix(makeBuffer(channels: [left, right, third], interleaved: interleaved)))
            for (actual, wanted) in zip(stereo, expected) { XCTAssertEqual(actual, wanted, accuracy: 1e-6) }
            XCTAssertEqual(multi, stereo)
        }
        let opposite = try XCTUnwrap(AudioFrameConverter.downmix(makeBuffer(channels: [left, left.map { -$0 }], interleaved: false)))
        XCTAssertEqual(opposite, [0, 0, 0, 0])
    }

    func testDownmixRejectsIntegerBuffers() throws {
        let format = try XCTUnwrap(AVAudioFormat(commonFormat: .pcmFormatInt16, sampleRate: 48_000, channels: 1, interleaved: false))
        let buffer = try XCTUnwrap(AVAudioPCMBuffer(pcmFormat: format, frameCapacity: 16))
        buffer.frameLength = 16
        XCTAssertNil(AudioFrameConverter.downmix(buffer))
    }

    func testConvertsCommonRatesTo16kHzWithWholeFrames() throws {
        for rate in [8_000.0, 16_000, 22_050, 44_100, 48_000, 96_000] {
            let (frames, tail) = try convert(sine(rate: rate, seconds: 1), rate: rate)
            XCTAssertTrue(frames.allSatisfy { $0.count % audioFrameSamples == 0 }, "\(rate) Hz frames are whole")
            let output = frames.flatMap { $0 } + tail
            XCTAssertEqual(Double(output.count), audioTargetRate, accuracy: 16, "\(rate) Hz output length")

            // Skip the resampler's edges; a 440 Hz tone keeps its frequency and level.
            let steady = output[800..<(output.count - 800)]
            let crossings = zip(steady, steady.dropFirst()).filter { ($0 < 0) != ($1 < 0) }.count
            XCTAssertEqual(Double(crossings), 880 * Double(steady.count) / audioTargetRate, accuracy: 3, "\(rate) Hz frequency")
            XCTAssertEqual(rms(steady), 0.5 / 2.0.squareRoot() * 32767, accuracy: 0.03 * 11585, "\(rate) Hz level")
        }
    }

    func testChunkingDoesNotChangeTheSignal() throws {
        for rate in [44_100.0, 48_000] {
            let signal = sine(rate: rate, seconds: 0.5, frequency: 1_000)
            let (chunkedFrames, chunkedTail) = try convert(signal, rate: rate)
            let (wholeFrames, wholeTail) = try convert(signal, rate: rate, chunks: [signal.count])
            let chunked = chunkedFrames.flatMap { $0 } + chunkedTail, whole = wholeFrames.flatMap { $0 } + wholeTail
            XCTAssertEqual(chunked.count, whole.count)
            let difference = zip(chunked, whole).map { abs(Int($0) - Int($1)) }.max() ?? 0
            XCTAssertLessThanOrEqual(difference, 1, "\(rate) Hz chunk boundaries are seamless")

            // No jump at frame boundaries beyond the tone's own slope.
            let steady = chunked[400..<(chunked.count - 400)]
            let slope = 2 * Double.pi * 1_000 / audioTargetRate * 0.5 * 32767
            let jump = zip(steady, steady.dropFirst()).map { abs(Double($1) - Double($0)) }.max() ?? 0
            XCTAssertLessThanOrEqual(jump, slope * 1.05 + 2, "\(rate) Hz continuity")
        }
    }

    func testCustomFrameLengthAndFinishCarriesTheRemainder() throws {
        let signal = sine(rate: 16_000, seconds: 0.1)
        let (frames, tail) = try convert(signal, rate: 16_000, frameLength: 7, chunks: [5, 11, 3])
        XCTAssertTrue(frames.allSatisfy { $0.count % 7 == 0 })
        XCTAssertLessThan(tail.count, 7)
        // At the target rate the samples pass through unchanged apart from quantization.
        XCTAssertEqual(frames.flatMap { $0 } + tail, signal.map(AudioFrameConverter.quantize))
    }

    func testFinishIsFinal() throws {
        let converter = try XCTUnwrap(AudioFrameConverter(sourceRate: 48_000))
        _ = converter.process(sine(rate: 48_000, seconds: 0.05))
        XCTAssertFalse(converter.finish().isEmpty)
        XCTAssertEqual(converter.finish(), [])
        XCTAssertEqual(converter.process(sine(rate: 48_000, seconds: 0.05)), [])
    }

    func testRejectsInvalidRates() {
        XCTAssertNil(AudioFrameConverter(sourceRate: 0))
        XCTAssertNil(AudioFrameConverter(sourceRate: .nan))
        XCTAssertNil(AudioFrameConverter(sourceRate: 48_000, frameLength: 0))
    }

    func testDeviceListIsValidJSON() throws {
        let pointer = try XCTUnwrap(verbic_audio_devices())
        let text = String(cString: pointer)
        verbic_free(pointer)
        let object = try XCTUnwrap(JSONSerialization.jsonObject(with: Data(text.utf8)) as? [String: Any])
        XCTAssertEqual(object["status"] as? Int, 0)
        let devices = try XCTUnwrap(object["devices"] as? [[String: String]])
        XCTAssertTrue(devices.allSatisfy { !($0["uid"] ?? "").isEmpty && $0["name"] != nil })
        if let uid = object["defaultUID"] as? String {
            XCTAssertTrue(devices.contains { $0["uid"] == uid })
            XCTAssertEqual(resolveAudioInputDevice(nil)?.uid, uid)
        } else {
            XCTAssertTrue(object["defaultUID"] is NSNull)
        }
        for device in devices { XCTAssertEqual(resolveAudioInputDevice(device["uid"])?.uid, device["uid"]) }
    }

    // A private aggregate device is visible to this process only and needs no microphone access.
    private func makePrivateAggregate() throws -> AudioObjectID {
        let description: [String: Any] = [
            kAudioAggregateDeviceUIDKey: "com.verbic.native-tests.\(UUID().uuidString)",
            kAudioAggregateDeviceNameKey: "Verbic Native Tests",
            kAudioAggregateDeviceIsPrivateKey: 1,
        ]
        var device = AudioObjectID(0)
        XCTAssertEqual(AudioHardwareCreateAggregateDevice(description as CFDictionary, &device), noErr)
        return try XCTUnwrap(device == 0 ? nil : device)
    }

    func testRemovedListenerIsNotCalledAgain() throws {
        let lock = NSLock()
        var counts = [AudioObjectID: Int]()
        let fired = expectation(description: "kept listener fired")
        fired.assertForOverFulfill = false
        let kept = try makePrivateAggregate(), removed = try makePrivateAggregate()
        let handler: (AudioObjectID) -> Void = { object in
            lock.lock(); counts[object, default: 0] += 1; lock.unlock()
            if object == kept { fired.fulfill() }
        }
        let keptListener = try XCTUnwrap(AudioPropertyListener(object: kept, selector: kAudioDevicePropertyDeviceIsAlive, handler: handler))
        let removedListener = try XCTUnwrap(AudioPropertyListener(object: removed, selector: kAudioDevicePropertyDeviceIsAlive, handler: handler))
        removedListener.remove()
        removedListener.remove()

        // Destroying an aggregate device changes its DeviceIsAlive, as an unplugged microphone does.
        XCTAssertEqual(AudioHardwareDestroyAggregateDevice(removed), noErr)
        XCTAssertEqual(AudioHardwareDestroyAggregateDevice(kept), noErr)
        wait(for: [fired], timeout: 5)
        // Notifications are asynchronous; give a stray one for the removed device time to arrive.
        Thread.sleep(forTimeInterval: 0.3)
        keptListener.remove()
        lock.lock(); defer { lock.unlock() }
        XCTAssertGreaterThan(counts[kept] ?? 0, 0)
        XCTAssertEqual(counts[removed] ?? 0, 0)
    }

    func testStartValidatesArgumentsBeforeOpeningAnyDevice() {
        XCTAssertEqual(verbic_audio_start(nil, nil, nil, nil), AudioStartError.missingCallback.rawValue)
        XCTAssertEqual(verbic_audio_start(nil, ignoreFrames, nil, nil), AudioStartError.missingCallback.rawValue)
        XCTAssertNil(resolveAudioInputDevice("com.verbic.native-tests.missing"))
        let result = "com.verbic.native-tests.missing".withCString { verbic_audio_start($0, ignoreFrames, ignoreErrors, nil) }
        XCTAssertEqual(result, AudioStartError.deviceNotFound.rawValue)
        XCTAssertEqual(verbic_audio_stop(Int64.max), -1)
    }
}
