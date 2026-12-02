import XCTest
import CoreAudio
@testable import VerbicNative

final class OutputVolumeTests: XCTestCase {
    func testInvalidEndpointReportsFailureWithoutTouchingHardware() {
        var volume: Float32 = 0
        XCTAssertNotEqual(verbic_output_volume_read(AudioObjectID(kAudioObjectUnknown), &volume), noErr)
        XCTAssertNotEqual(verbic_output_volume_write(AudioObjectID(kAudioObjectUnknown), 0.25), noErr)
        var observation: UnsafeMutableRawPointer?
        XCTAssertNotEqual(verbic_output_volume_watch(AudioObjectID(kAudioObjectUnknown), &observation), noErr)
        XCTAssertNil(observation)
    }
}
