import AVFAudio
import CoreAudio
import Foundation

// Calls are serialized by the dictation sound queue. Keep the player alive after play().
private var currentSound: AVAudioPlayer?

@_cdecl("verbic_recording_sound_play")
public func recordingSoundPlay(_ bytes: UnsafePointer<UInt8>, _ length: Int32) -> Int32 {
    guard let player = try? AVAudioPlayer(data: Data(bytes: bytes, count: Int(length))) else { return 0 }
    currentSound?.stop()
    currentSound = player
    return player.play() ? 1 : 0
}

@_cdecl("verbic_endpoint_sound_start")
public func endpointSoundStart(_ device: UInt32, _ bytes: UnsafePointer<UInt8>, _ length: Int32) -> UnsafeMutableRawPointer? {
    guard let uid = stringProperty(device, kAudioDevicePropertyDeviceUID),
          let player = try? AVAudioPlayer(data: Data(bytes: bytes, count: Int(length))) else { return nil }
    player.currentDevice = uid
    guard player.currentDevice == uid, player.play() else { return nil }
    return Unmanaged.passRetained(player).toOpaque()
}

@_cdecl("verbic_endpoint_sound_finished")
public func endpointSoundFinished(_ handle: UnsafeMutableRawPointer) -> Int32 {
    Unmanaged<AVAudioPlayer>.fromOpaque(handle).takeUnretainedValue().isPlaying ? 0 : 1
}

@_cdecl("verbic_endpoint_sound_stop")
public func endpointSoundStop(_ handle: UnsafeMutableRawPointer) {
    Unmanaged<AVAudioPlayer>.fromOpaque(handle).takeRetainedValue().stop()
}
