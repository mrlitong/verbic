import AppKit
import ApplicationServices
import AVFoundation

// Status functions never prompt. Request functions may show a system prompt and are only
// called from explicit user actions.

let permissionSettingsURLs = [
    "x-apple.systempreferences:com.apple.preference.security?Privacy_Accessibility",
    "x-apple.systempreferences:com.apple.preference.security?Privacy_ListenEvent",
    "x-apple.systempreferences:com.apple.preference.security?Privacy_Microphone",
]

/// Returns 1 when this process is trusted for Accessibility, otherwise 0.
@_cdecl("verbic_permissions_accessibility_status")
public func verbic_permissions_accessibility_status() -> Int32 {
    AXIsProcessTrusted() ? 1 : 0
}

/// Shows the system Accessibility prompt when not yet trusted; returns the current trust (1/0).
@_cdecl("verbic_permissions_accessibility_request")
public func verbic_permissions_accessibility_request() -> Int32 {
    let options = [kAXTrustedCheckOptionPrompt.takeUnretainedValue() as String: true] as CFDictionary
    return AXIsProcessTrustedWithOptions(options) ? 1 : 0
}

/// Returns 1 when Input Monitoring is granted, otherwise 0.
@_cdecl("verbic_permissions_input_monitoring_status")
public func verbic_permissions_input_monitoring_status() -> Int32 {
    CGPreflightListenEventAccess() ? 1 : 0
}

/// Asks for Input Monitoring; returns 1 when already granted, otherwise 0.
@_cdecl("verbic_permissions_input_monitoring_request")
public func verbic_permissions_input_monitoring_request() -> Int32 {
    CGRequestListenEventAccess() ? 1 : 0
}

/// Returns AVAuthorizationStatus: 0 not determined, 1 restricted, 2 denied, 3 authorized.
@_cdecl("verbic_permissions_microphone_status")
public func verbic_permissions_microphone_status() -> Int32 {
    Int32(AVCaptureDevice.authorizationStatus(for: .audio).rawValue)
}

/// Requests microphone access; the callback runs once on an arbitrary thread with 1 (granted) or 0.
@_cdecl("verbic_permissions_microphone_request")
public func verbic_permissions_microphone_request(
    _ callback: (@convention(c) (UnsafeMutableRawPointer?, Int32) -> Void)?,
    _ context: UnsafeMutableRawPointer?
) {
    guard let callback else { return }
    let address = UInt(bitPattern: context)
    AVCaptureDevice.requestAccess(for: .audio) { granted in
        callback(UnsafeMutableRawPointer(bitPattern: address), granted ? 1 : 0)
    }
}

/// Opens the privacy pane: 0 Accessibility, 1 Input Monitoring, 2 Microphone.
/// Returns 0 on success, -1 for an unknown pane, -2 when the URL could not be opened.
@_cdecl("verbic_permissions_open_settings")
public func verbic_permissions_open_settings(_ pane: Int32) -> Int32 {
    guard pane >= 0, Int(pane) < permissionSettingsURLs.count,
          let url = URL(string: permissionSettingsURLs[Int(pane)]) else { return -1 }
    return NSWorkspace.shared.open(url) ? 0 : -2
}
