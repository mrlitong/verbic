import Foundation
import CoreAudio
import AudioToolbox

private func outputVolumeAddress() -> AudioObjectPropertyAddress {
    AudioObjectPropertyAddress(
        mSelector: kAudioHardwareServiceDeviceProperty_VirtualMainVolume,
        mScope: kAudioDevicePropertyScopeOutput,
        mElement: kAudioObjectPropertyElementMain)
}

// The public virtual-main control preserves the device's channel balance. No audio
// capture, voice processing, permission request or playback stream is involved.
@_cdecl("verbic_output_volume_open")
public func verbic_output_volume_open(_ result: UnsafeMutablePointer<UInt32>) -> Int32 {
    var address = AudioObjectPropertyAddress(
        mSelector: kAudioHardwarePropertyDefaultOutputDevice,
        mScope: kAudioObjectPropertyScopeGlobal,
        mElement: kAudioObjectPropertyElementMain)
    var device = AudioObjectID(kAudioObjectUnknown)
    var size = UInt32(MemoryLayout<AudioObjectID>.size)
    let status = AudioObjectGetPropertyData(AudioObjectID(kAudioObjectSystemObject), &address, 0, nil, &size, &device)
    guard status == noErr else { return status }
    var volumeAddress = outputVolumeAddress()
    guard AudioObjectHasProperty(device, &volumeAddress) else { return kAudioHardwareUnknownPropertyError }
    var writable = DarwinBoolean(false)
    let propertyStatus = AudioObjectIsPropertySettable(device, &volumeAddress, &writable)
    guard propertyStatus == noErr else { return propertyStatus }
    guard writable.boolValue else { return kAudioHardwareUnsupportedOperationError }
    result.pointee = device
    return noErr
}

@_cdecl("verbic_output_volume_read")
public func verbic_output_volume_read(_ device: UInt32, _ result: UnsafeMutablePointer<Float32>) -> Int32 {
    var address = outputVolumeAddress()
    var size = UInt32(MemoryLayout<Float32>.size)
    return AudioObjectGetPropertyData(device, &address, 0, nil, &size, result)
}

@_cdecl("verbic_output_volume_db")
public func verbic_output_volume_db(_ device: UInt32) -> Float32 {
    func decibels(_ element: UInt32) -> Float32? {
        var address = AudioObjectPropertyAddress(mSelector: kAudioDevicePropertyVolumeDecibels,
            mScope: kAudioDevicePropertyScopeOutput, mElement: element)
        var value: Float32 = 0
        var size = UInt32(MemoryLayout.size(ofValue: value))
        return AudioObjectGetPropertyData(device, &address, 0, nil, &size, &value) == noErr ? value : nil
    }
    // Virtual main can be backed by stereo channel controls instead of one main control.
    return decibels(kAudioObjectPropertyElementMain) ?? [decibels(1), decibels(2)].compactMap { $0 }.max() ?? .nan
}

@_cdecl("verbic_output_volume_write")
public func verbic_output_volume_write(_ device: UInt32, _ volume: Float32) -> Int32 {
    var address = outputVolumeAddress()
    var value = volume
    return AudioObjectSetPropertyData(device, &address, 0, nil, UInt32(MemoryLayout<Float32>.size), &value)
}

// Observe only after our initial writes, so any subsequent volume notification belongs
// to another actor, even when that actor eventually returns to the same volume.
final class OutputVolumeChanges {
    private let lock = NSLock()
    private var changed = false
    var listener: AudioPropertyListener?

    func markChanged() { lock.lock(); changed = true; lock.unlock() }
    var hasChanged: Bool { lock.lock(); defer { lock.unlock() }; return changed }
}

@_cdecl("verbic_output_volume_watch")
public func verbic_output_volume_watch(_ device: UInt32, _ result: UnsafeMutablePointer<UnsafeMutableRawPointer?>) -> Int32 {
    result.pointee = nil
    let changes = OutputVolumeChanges()
    changes.listener = AudioPropertyListener(object: device,
        selector: kAudioHardwareServiceDeviceProperty_VirtualMainVolume,
        scope: kAudioDevicePropertyScopeOutput) { [weak changes] _ in changes?.markChanged() }
    guard changes.listener != nil else { return kAudioHardwareUnspecifiedError }
    result.pointee = Unmanaged.passRetained(changes).toOpaque()
    return noErr
}

@_cdecl("verbic_output_volume_changed")
public func verbic_output_volume_changed(_ observation: UnsafeMutableRawPointer) -> Int32 {
    Unmanaged<OutputVolumeChanges>.fromOpaque(observation).takeUnretainedValue().hasChanged ? 1 : 0
}

@_cdecl("verbic_output_volume_unwatch")
public func verbic_output_volume_unwatch(_ observation: UnsafeMutableRawPointer) {
    Unmanaged<OutputVolumeChanges>.fromOpaque(observation).takeRetainedValue().listener?.remove()
}
