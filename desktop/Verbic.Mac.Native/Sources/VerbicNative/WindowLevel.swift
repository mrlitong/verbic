import AppKit
import ApplicationServices
import CoreGraphics
import Foundation

// Floating windows for the dictation capsule and the result card. Avalonia already provides a
// borderless, transparent, shadowless window at NSFloatingWindowLevel (Topmost) that is shown
// with orderFront instead of makeKeyAndOrderFront (ShowActivated=false). These exports add what
// Avalonia cannot express: joining every Space and full-screen app, never activating the
// application when clicked, and never becoming the key window.
// Every function takes the NSWindow pointer from Avalonia's TryGetPlatformHandle (descriptor
// "NSWindow") and must be called on the main thread, which is Avalonia's UI thread.

/// Bits of the verbic_window_make_floating_panel result.
let windowAppliedAllSpaces: Int32 = 1
let windowAppliedNoActivation: Int32 = 2
let windowAppliedNoKey: Int32 = 4

// fullScreenAuxiliary allows accompanying a full-screen window; canJoinAllApplications
// explicitly lets this regular NSWindow join OTHER applications' full-screen Spaces.
let floatingPanelBehavior: NSWindow.CollectionBehavior = [.canJoinAllSpaces, .canJoinAllApplications, .fullScreenAuxiliary, .stationary, .ignoresCycle]
// Members of the same exclusive groups as floatingPanelBehavior (Spaces, Exposé, cycling, full screen).
let floatingPanelConflicts: NSWindow.CollectionBehavior = [.moveToActiveSpace, .managed, .transient, .participatesInCycle, .fullScreenPrimary, .fullScreenNone, .primary, .auxiliary]

func windowFromHandle(_ handle: UnsafeMutableRawPointer?) -> NSWindow? {
    guard let handle else { return nil }
    return Unmanaged<AnyObject>.fromOpaque(handle).takeUnretainedValue() as? NSWindow
}

/// Reads a private BOOL getter when the class implements it.
func windowFlag(_ window: NSWindow, _ name: String) -> Bool? {
    let selector = NSSelectorFromString(name)
    guard window.responds(to: selector) else { return nil }
    typealias Getter = @convention(c) (AnyObject, Selector) -> Bool
    return unsafeBitCast(window.method(for: selector), to: Getter.self)(window, selector)
}

/// Calls a one-BOOL setter when the class implements it; returns whether it did.
func windowSetFlag(_ window: NSWindow, _ name: String, _ value: Bool) -> Bool {
    let selector = NSSelectorFromString(name)
    guard window.responds(to: selector) else { return false }
    typealias Setter = @convention(c) (AnyObject, Selector, Bool) -> Void
    unsafeBitCast(window.method(for: selector), to: Setter.self)(window, selector, value)
    return true
}

/// Turns an Avalonia window into a floating panel: visible on every Space and over full-screen
/// apps, stationary in Mission Control, skipped by window cycling, clickable without activating
/// the application, and never key. Idempotent. Returns the applied bits, -1 when the handle is
/// not an NSWindow, -2 off the main thread.
@_cdecl("verbic_window_make_floating_panel")
public func verbic_window_make_floating_panel(_ handle: UnsafeMutableRawPointer?) -> Int32 {
    guard Thread.isMainThread else { return -2 }
    guard let window = windowFromHandle(handle) else { return -1 }
    var applied: Int32 = 0

    var behavior = window.collectionBehavior
    behavior.subtract(floatingPanelConflicts)
    behavior.formUnion(floatingPanelBehavior)
    window.collectionBehavior = behavior
    if window.collectionBehavior.isSuperset(of: floatingPanelBehavior) { applied |= windowAppliedAllSpaces }

    // NSPanel's .nonactivatingPanel style sets this flag; NSWindow ignores the public style bit,
    // and Avalonia creates NSWindow subclasses. Clicks then reach the window while the
    // application stays inactive and the user's text field keeps focus.
    _ = windowSetFlag(window, "_setPreventsActivation:", true)
    if windowFlag(window, "_preventsActivation") == true { applied |= windowAppliedNoActivation }

    // Avalonia's AvnWindow answers canBecomeKeyWindow from this flag; plain borderless windows
    // already refuse.
    _ = windowSetFlag(window, "setCanBecomeKeyWindow:", false)
    if !window.canBecomeKey { applied |= windowAppliedNoKey }

    window.hidesOnDeactivate = false
    return applied
}

/// Describes the window as JSON (AppKit state plus the window server's layer and on-screen flag),
/// or NULL when the handle is not an NSWindow or off the main thread. Release with verbic_free.
@_cdecl("verbic_window_describe")
public func verbic_window_describe(_ handle: UnsafeMutableRawPointer?) -> UnsafeMutablePointer<CChar>? {
    guard Thread.isMainThread, let window = windowFromHandle(handle) else { return nil }
    let frame = window.frame
    var info: [String: Any] = [
        "className": NSStringFromClass(type(of: window)),
        "windowNumber": window.windowNumber,
        "level": window.level.rawValue,
        "collectionBehavior": window.collectionBehavior.rawValue,
        "styleMask": window.styleMask.rawValue,
        "isVisible": window.isVisible,
        "isKeyWindow": window.isKeyWindow,
        "isMainWindow": window.isMainWindow,
        "canBecomeKey": window.canBecomeKey,
        "canBecomeMain": window.canBecomeMain,
        "isOnActiveSpace": window.isOnActiveSpace,
        "occlusionVisible": window.occlusionState.contains(.visible),
        "ignoresMouseEvents": window.ignoresMouseEvents,
        "hidesOnDeactivate": window.hidesOnDeactivate,
        "hasShadow": window.hasShadow,
        "isOpaque": window.isOpaque,
        "alphaValue": window.alphaValue,
        "backgroundAlpha": window.backgroundColor.usingColorSpace(.sRGB)?.alphaComponent ?? -1,
        "frame": [frame.origin.x, frame.origin.y, frame.size.width, frame.size.height],
        "backingScale": window.backingScaleFactor,
    ]
    if let prevents = windowFlag(window, "_preventsActivation") { info["preventsActivation"] = prevents }
    if let screen = window.screen { info["screen"] = screen.localizedName }
    if window.windowNumber > 0,
       let list = CGWindowListCopyWindowInfo([.optionIncludingWindow], CGWindowID(window.windowNumber)) as? [[String: Any]],
       let entry = list.first {
        info["serverLayer"] = entry[kCGWindowLayer as String] ?? NSNull()
        info["serverOnScreen"] = entry[kCGWindowIsOnscreen as String] ?? false
        info["serverAlpha"] = entry[kCGWindowAlpha as String] ?? NSNull()
    }
    return windowJSON(info)
}

/// Writes the pointer location in Avalonia screen coordinates (points, origin at the top-left of
/// the primary display). Returns 0, or -1 when there is no display or a pointer is missing.
@_cdecl("verbic_window_cursor_location")
public func verbic_window_cursor_location(_ x: UnsafeMutablePointer<Double>?, _ y: UnsafeMutablePointer<Double>?) -> Int32 {
    guard let x, let y, let primary = NSScreen.screens.first else { return -1 }
    let location = NSEvent.mouseLocation
    x.pointee = location.x
    y.pointee = primary.frame.maxY - location.y
    return 0
}

func windowJSON(_ info: [String: Any]) -> UnsafeMutablePointer<CChar>? {
    guard let data = try? JSONSerialization.data(withJSONObject: info, options: [.sortedKeys]),
          let text = String(data: data, encoding: .utf8) else { return nil }
    return makeCString(text)
}
