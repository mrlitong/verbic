import Foundation
import AppKit

// The distributed notification center delivers only through the main run loop, whatever
// thread registered the observer. Callbacks therefore run on the main thread, and only
// while the host runs its main run loop (the Avalonia UI thread does; console hosts can
// call verbic_native_run_main_loop).

let appearanceChangedNotification = "AppleInterfaceThemeChangedNotification"

public typealias AppearanceCallback = @convention(c) (UnsafeMutableRawPointer?, Int32) -> Void

func appearanceIsDark() -> Bool {
    // Synchronize first: a long-lived process may otherwise read a cached global domain.
    CFPreferencesAppSynchronize(kCFPreferencesAnyApplication)
    let style = CFPreferencesCopyAppValue("AppleInterfaceStyle" as CFString, kCFPreferencesAnyApplication) as? String
    return style?.caseInsensitiveCompare("Dark") == .orderedSame
}

final class DistributedObservers: @unchecked Sendable {
    static let shared = DistributedObservers()
    private struct Observation {
        let name: String
        let callback: AppearanceCallback
        let context: UInt
        // The second callback argument: the appearance for theme changes, 0 for plain signals.
        let value: () -> Int32
    }
    // Recursive so a callback may remove its own observer. Callbacks run under the lock,
    // which is what lets unobserve guarantee that no callback is still running afterwards.
    private let lock = NSRecursiveLock()
    private var observations: [Int64: Observation] = [:]
    private var nextToken: Int64 = 1

    func observe(name: String, callback: AppearanceCallback, context: UnsafeMutableRawPointer?,
                 value: @escaping () -> Int32 = { appearanceIsDark() ? 1 : 0 }) -> Int64 {
        lock.lock(); defer { lock.unlock() }
        let token = nextToken
        nextToken += 1
        observations[token] = Observation(name: name, callback: callback, context: UInt(bitPattern: context), value: value)
        // The token doubles as the observer identity, so a late delivery never dereferences freed memory.
        CFNotificationCenterAddObserver(
            CFNotificationCenterGetDistributedCenter(),
            UnsafeRawPointer(bitPattern: UInt(token)),
            { _, observer, _, _, _ in
                DistributedObservers.shared.deliver(Int64(Int(bitPattern: observer)))
            },
            name as CFString, nil,
            // NSApplication suspends ordinary delivery while the app is inactive.
            .deliverImmediately)
        return token
    }

    func unobserve(_ token: Int64) -> Bool {
        lock.lock(); defer { lock.unlock() }
        guard let observation = observations.removeValue(forKey: token) else { return false }
        CFNotificationCenterRemoveObserver(
            CFNotificationCenterGetDistributedCenter(),
            UnsafeRawPointer(bitPattern: UInt(token)),
            CFNotificationName(observation.name as CFString), nil)
        return true
    }

    private func deliver(_ token: Int64) {
        lock.lock(); defer { lock.unlock() }
        guard let observation = observations[token] else { return }
        observation.callback(UnsafeMutableRawPointer(bitPattern: observation.context), observation.value())
    }
}

/// Returns 1 when the system appearance is Dark, otherwise 0.
@_cdecl("verbic_appearance_is_dark")
public func verbic_appearance_is_dark() -> Int32 {
    appearanceIsDark() ? 1 : 0
}

/// Registers for appearance changes. The callback receives the context and the new is-dark
/// value on the main thread. Returns a token (> 0), or 0 without a callback.
@_cdecl("verbic_appearance_observe")
public func verbic_appearance_observe(_ callback: AppearanceCallback?, _ context: UnsafeMutableRawPointer?) -> Int64 {
    guard let callback else { return 0 }
    return DistributedObservers.shared.observe(name: appearanceChangedNotification, callback: callback, context: context)
}

/// Removes an observer. Once it returns no callback for the token is running or will run,
/// so the caller may release its context. Returns 0, or -1 for an unknown token.
@_cdecl("verbic_appearance_unobserve")
public func verbic_appearance_unobserve(_ token: Int64) -> Int32 {
    DistributedObservers.shared.unobserve(token) ? 0 : -1
}

@_cdecl("verbic_appearance_reduce_motion")
public func verbic_appearance_reduce_motion() -> Int32 {
    NSWorkspace.shared.accessibilityDisplayShouldReduceMotion ? 1 : 0
}
