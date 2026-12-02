import Foundation

// Single instance: a second launch finds the running app's lock, asks it to show its main
// window through a distributed notification in the user's session, then exits. Delivery
// follows Appearance.swift (main run loop, callbacks under the observer lock).

let showMainNotification = "com.verbic.mac.show"

/// Asks a running Verbic to show its main window. Delivered immediately, even while the
/// receiving app is inactive.
@_cdecl("verbic_instance_post_show")
public func verbic_instance_post_show() {
    postShowMain(name: showMainNotification)
}

func postShowMain(name: String) {
    CFNotificationCenterPostNotification(CFNotificationCenterGetDistributedCenter(),
                                         CFNotificationName(name as CFString), nil, nil, true)
}

/// Registers for show requests. The callback receives the context and 0 on the main thread.
/// Returns a token (> 0), or 0 without a callback.
@_cdecl("verbic_instance_observe_show")
public func verbic_instance_observe_show(_ callback: AppearanceCallback?, _ context: UnsafeMutableRawPointer?) -> Int64 {
    guard let callback else { return 0 }
    return DistributedObservers.shared.observe(name: showMainNotification, callback: callback, context: context, value: { 0 })
}

/// Removes a show observer; same guarantees as verbic_appearance_unobserve. Returns 0, or -1
/// for an unknown token.
@_cdecl("verbic_instance_unobserve")
public func verbic_instance_unobserve(_ token: Int64) -> Int32 {
    DistributedObservers.shared.unobserve(token) ? 0 : -1
}
