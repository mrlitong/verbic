import AppKit
import ApplicationServices
import Carbon.HIToolbox
import CoreGraphics
import Foundation

// Keyboard listener: one CGEventTap per handle, owned by a dedicated thread's run loop.
// The library only reports raw transitions; shortcut matching and gesture state live in C#.
// Taps are created only after a permission preflight succeeds, so starting never prompts.

/// Key callback: context, macOS key code, down (1/0), auto-repeat (1/0), injection flags
/// (KeyboardInjection), whether this tap can swallow events (1/0) and the event's
/// CGEventFlags. Runs on the tap thread; a nonzero result swallows the event when the tap
/// is intercepting and is ignored otherwise. Keep it short: a slow callback disables the tap.
public typealias KeyboardCallback = @convention(c) (UnsafeMutableRawPointer?, Int32, Int32, Int32, Int32, Int32, UInt64) -> Int32

/// Notice callback: context and a KeyboardNotice value, on the tap thread.
public typealias KeyboardNoticeCallback = @convention(c) (UnsafeMutableRawPointer?, Int32) -> Void

/// Session callback: context and a KeyboardSessionEvent value, on the main thread.
public typealias KeyboardSessionCallback = @convention(c) (UnsafeMutableRawPointer?, Int32) -> Void

enum KeyboardStartError: Int32 {
    case missingCallback = -1
    // Neither Accessibility nor Input Monitoring is granted; no tap was attempted.
    case notPermitted = -2
    // A permission reports granted but the system refused every tap kind.
    case tapRefused = -3
    // The tap thread did not report back in time.
    case threadFailed = -4
}

enum KeyboardTapMode: Int32 {
    case listenOnly = 1
    case intercepting = 2
}

enum KeyboardNotice: Int32 {
    case reenabledAfterTimeout = 1
    case reenabledAfterUserInput = 2
    case reenableFailed = 3
}

enum KeyboardSessionEvent: Int32 {
    case didWake = 1
    case sessionDidBecomeActive = 2
    case sessionDidResignActive = 3
    case screenLocked = 4
    case screenUnlocked = 5
}

/// Bits of the injection value passed to the key callback.
struct KeyboardInjection: OptionSet {
    let rawValue: Int32
    // Carries verbicSyntheticEventTag in kCGEventSourceUserData; always ours.
    static let tagged = KeyboardInjection(rawValue: 1)
    // Posted by this process.
    static let ownProcess = KeyboardInjection(rawValue: 2)
    // Posted through a non-HID event source by any process.
    static let synthetic = KeyboardInjection(rawValue: 4)
}

/// Value the input module writes to kCGEventSourceUserData on posted events; the same
/// constant as Windows' DesktopInput.SyntheticTag.
let verbicSyntheticEventTag: Int64 = 0x4B50534B

// Device-dependent modifier bits (IOKit NX_DEVICE*KEYMASK) carried in CGEventFlags.
enum DeviceModifier {
    static let leftControl: UInt64 = 0x0000_0001
    static let leftShift: UInt64 = 0x0000_0002
    static let rightShift: UInt64 = 0x0000_0004
    static let leftCommand: UInt64 = 0x0000_0008
    static let rightCommand: UInt64 = 0x0000_0010
    static let leftOption: UInt64 = 0x0000_0020
    static let rightOption: UInt64 = 0x0000_0040
    static let rightControl: UInt64 = 0x0000_2000
    static let all: UInt64 = 0x0000_207F
}

struct ModifierKey {
    let deviceMask: UInt64
    let siblingMask: UInt64
    let genericMask: UInt64
}

// Modifier key codes (Carbon kVK_*) and the flag bits that describe them.
let modifierKeys: [Int: ModifierKey] = [
    kVK_Command: ModifierKey(deviceMask: DeviceModifier.leftCommand, siblingMask: DeviceModifier.rightCommand, genericMask: CGEventFlags.maskCommand.rawValue),
    kVK_RightCommand: ModifierKey(deviceMask: DeviceModifier.rightCommand, siblingMask: DeviceModifier.leftCommand, genericMask: CGEventFlags.maskCommand.rawValue),
    kVK_Shift: ModifierKey(deviceMask: DeviceModifier.leftShift, siblingMask: DeviceModifier.rightShift, genericMask: CGEventFlags.maskShift.rawValue),
    kVK_RightShift: ModifierKey(deviceMask: DeviceModifier.rightShift, siblingMask: DeviceModifier.leftShift, genericMask: CGEventFlags.maskShift.rawValue),
    kVK_Option: ModifierKey(deviceMask: DeviceModifier.leftOption, siblingMask: DeviceModifier.rightOption, genericMask: CGEventFlags.maskAlternate.rawValue),
    kVK_RightOption: ModifierKey(deviceMask: DeviceModifier.rightOption, siblingMask: DeviceModifier.leftOption, genericMask: CGEventFlags.maskAlternate.rawValue),
    kVK_Control: ModifierKey(deviceMask: DeviceModifier.leftControl, siblingMask: DeviceModifier.rightControl, genericMask: CGEventFlags.maskControl.rawValue),
    kVK_RightControl: ModifierKey(deviceMask: DeviceModifier.rightControl, siblingMask: DeviceModifier.leftControl, genericMask: CGEventFlags.maskControl.rawValue),
]

private func fnIsDown(_ flags: UInt64) -> Bool {
    flags & CGEventFlags.maskSecondaryFn.rawValue != 0
}

/// Direction of a flagsChanged event: true down, false up, nil when the event is not a
/// reportable key transition. The device bit of the key decides when present. Some
/// remapped or synthetic events carry only the generic bit; then a cleared generic bit
/// means up, and a set one toggles the tracked state (the other side may still be held).
/// Caps Lock is ignored: its flag is the lock state, and the key reports no release.
/// Fn reports its secondary-function bit.
func modifierTransition(keyCode: Int, flags: UInt64, wasDown: Bool) -> Bool? {
    if keyCode == kVK_Function { return fnIsDown(flags) }
    guard let key = modifierKeys[keyCode] else { return nil }
    if flags & key.genericMask == 0 { return false }
    if flags & (key.deviceMask | key.siblingMask) != 0 { return flags & key.deviceMask != 0 }
    return !wasDown
}

func injectionFlags(userData: Int64, sourcePid: Int64, ownPid: Int64, sourceStateID: Int64) -> KeyboardInjection {
    var result: KeyboardInjection = []
    if userData == verbicSyntheticEventTag { result.insert(.tagged) }
    if sourcePid != 0 && sourcePid == ownPid { result.insert(.ownProcess) }
    if sourceStateID != Int64(CGEventSourceStateID.hidSystemState.rawValue) { result.insert(.synthetic) }
    return result
}

/// Tap kinds to try, in order. Each needs its permission so creating it cannot prompt;
/// an Accessibility-trusted process may also listen.
func tapPlan(accessibility: Bool, listenAccess: Bool, listenOnlyRequested: Bool) -> [KeyboardTapMode] {
    var plan: [KeyboardTapMode] = []
    if accessibility && !listenOnlyRequested { plan.append(.intercepting) }
    if accessibility || listenAccess { plan.append(.listenOnly) }
    return plan
}

let keyboardEventMask: CGEventMask =
    (1 << CGEventType.keyDown.rawValue) | (1 << CGEventType.keyUp.rawValue) | (1 << CGEventType.flagsChanged.rawValue)

final class KeyboardTap: @unchecked Sendable {
    let callback: KeyboardCallback
    let notice: KeyboardNoticeCallback?
    let context: UInt
    let plan: [KeyboardTapMode]
    // Recursive so a callback may stop its own tap. Callbacks run under it, which is what
    // lets stop guarantee that none is running or will run afterwards.
    let lock = NSRecursiveLock()
    var stopped = false
    // Owned by the tap thread.
    var tap: CFMachPort?
    var runLoop: CFRunLoop?
    var mode: KeyboardTapMode = .listenOnly
    var heldModifiers = Set<Int>()
    let started = DispatchSemaphore(value: 0)
    let finished = DispatchSemaphore(value: 0)
    var startResult: Int32 = KeyboardStartError.threadFailed.rawValue
    var thread: Thread?

    init(callback: KeyboardCallback, notice: KeyboardNoticeCallback?, context: UnsafeMutableRawPointer?, plan: [KeyboardTapMode]) {
        self.callback = callback
        self.notice = notice
        self.context = UInt(bitPattern: context)
        self.plan = plan
    }

    var contextPointer: UnsafeMutableRawPointer? { UnsafeMutableRawPointer(bitPattern: context) }

    // Runs on the tap thread: creates the tap, reports, then serves events until stopped.
    func run() {
        let refcon = Unmanaged.passUnretained(self).toOpaque()
        for candidate in plan {
            tap = CGEvent.tapCreate(
                tap: .cgSessionEventTap, place: .headInsertEventTap,
                options: candidate == .intercepting ? .defaultTap : .listenOnly,
                eventsOfInterest: keyboardEventMask, callback: keyboardTapCallback, userInfo: refcon)
            if tap != nil { mode = candidate; break }
        }
        guard let tap else {
            startResult = KeyboardStartError.tapRefused.rawValue
            started.signal()
            finished.signal()
            return
        }
        let source = CFMachPortCreateRunLoopSource(kCFAllocatorDefault, tap, 0)
        let loop = CFRunLoopGetCurrent()
        CFRunLoopAddSource(loop, source, .commonModes)
        CGEvent.tapEnable(tap: tap, enable: true)
        lock.lock()
        runLoop = loop
        lock.unlock()
        startResult = 0
        started.signal()
        // stop() also wakes the loop; the timeout only bounds a stop that raced the first run.
        while !isStopped { _ = CFRunLoopRunInMode(.defaultMode, 1, false) }
        CGEvent.tapEnable(tap: tap, enable: false)
        CFRunLoopRemoveSource(loop, source, .commonModes)
        CFMachPortInvalidate(tap)
        self.tap = nil
        finished.signal()
    }

    func handle(_ type: CGEventType, _ event: CGEvent) -> Unmanaged<CGEvent>? {
        let pass = Unmanaged.passUnretained(event)
        if type == .tapDisabledByTimeout || type == .tapDisabledByUserInput {
            guard let tap else { return pass }
            CGEvent.tapEnable(tap: tap, enable: true)
            let value: KeyboardNotice = !CGEvent.tapIsEnabled(tap: tap) ? .reenableFailed
                : type == .tapDisabledByTimeout ? .reenabledAfterTimeout : .reenabledAfterUserInput
            // A missed release while disabled is repaired by the C# key-state poll.
            heldModifiers.removeAll()
            lock.lock(); defer { lock.unlock() }
            if !stopped { notice?(contextPointer, value.rawValue) }
            return pass
        }
        guard type == .keyDown || type == .keyUp || type == .flagsChanged else { return pass }
        let keyCode = Int(event.getIntegerValueField(.keyboardEventKeycode))
        let flags = event.flags.rawValue
        let down: Bool
        var isRepeat = false
        if type == .flagsChanged {
            guard let direction = modifierTransition(keyCode: keyCode, flags: flags, wasDown: heldModifiers.contains(keyCode)) else { return pass }
            if direction { heldModifiers.insert(keyCode) } else { heldModifiers.remove(keyCode) }
            down = direction
        } else {
            down = type == .keyDown
            isRepeat = event.getIntegerValueField(.keyboardEventAutorepeat) != 0
        }
        let injected = injectionFlags(
            userData: event.getIntegerValueField(.eventSourceUserData),
            sourcePid: event.getIntegerValueField(.eventSourceUnixProcessID),
            ownPid: Int64(getpid()),
            sourceStateID: event.getIntegerValueField(.eventSourceStateID))
        let intercepting = mode == .intercepting
        lock.lock(); defer { lock.unlock() }
        if stopped { return pass }
        let result = callback(contextPointer, Int32(keyCode), down ? 1 : 0, isRepeat ? 1 : 0, injected.rawValue, intercepting ? 1 : 0, flags)
        return result != 0 && intercepting ? nil : pass
    }

    // Returns 0 when enabled, 1 when it had to be re-enabled, -2 when it stays disabled.
    func ensureEnabled() -> Int32 {
        lock.lock(); defer { lock.unlock() }
        guard !stopped, let tap else { return -2 }
        if CGEvent.tapIsEnabled(tap: tap) { return 0 }
        CGEvent.tapEnable(tap: tap, enable: true)
        return CGEvent.tapIsEnabled(tap: tap) ? 1 : -2
    }

    var isStopped: Bool {
        lock.lock(); defer { lock.unlock() }
        return stopped
    }

    func stop(waitForThread: Bool = true) {
        lock.lock()
        stopped = true
        let loop = runLoop
        lock.unlock()
        if let loop { CFRunLoopStop(loop) }
        // The tap thread cleans up after its run loop exits; it cannot wait for itself.
        if waitForThread, let thread, Thread.current !== thread { finished.wait() }
    }
}

private let keyboardTapCallback: CGEventTapCallBack = { _, type, event, refcon in
    guard let refcon else { return Unmanaged.passUnretained(event) }
    return Unmanaged<KeyboardTap>.fromOpaque(refcon).takeUnretainedValue().handle(type, event)
}

final class KeyboardTaps: @unchecked Sendable {
    static let shared = KeyboardTaps()
    private let lock = NSLock()
    private var taps: [Int32: KeyboardTap] = [:]
    private var nextHandle: Int32 = 1

    func start(_ tap: KeyboardTap) -> Int32 {
        let thread = Thread { tap.run() }
        thread.name = "Verbic.Keyboard"
        thread.qualityOfService = .userInteractive
        tap.thread = thread
        thread.start()
        guard tap.started.wait(timeout: .now() + 5) == .success else {
            tap.stop(waitForThread: false)
            return KeyboardStartError.threadFailed.rawValue
        }
        if tap.startResult != 0 { return tap.startResult }
        lock.lock(); defer { lock.unlock() }
        let handle = nextHandle
        nextHandle = nextHandle == Int32.max ? 1 : nextHandle + 1
        taps[handle] = tap
        return handle
    }

    func find(_ handle: Int32) -> KeyboardTap? {
        lock.lock(); defer { lock.unlock() }
        return taps[handle]
    }

    func remove(_ handle: Int32) -> KeyboardTap? {
        lock.lock(); defer { lock.unlock() }
        return taps.removeValue(forKey: handle)
    }
}

/// Starts listening for keyDown, keyUp and flagsChanged on a dedicated run-loop thread.
/// Tries a swallowing tap first (Accessibility) and falls back to listen-only (Input
/// Monitoring); options bit 0 forces listen-only. Never prompts: a tap kind is attempted
/// only when its permission preflight passes. Returns a handle (> 0), or -1 without a
/// callback, -2 without either permission, -3 when the system refused every tap, -4 when
/// the thread did not start.
@_cdecl("verbic_keyboard_start")
public func verbic_keyboard_start(_ callback: KeyboardCallback?, _ notice: KeyboardNoticeCallback?, _ context: UnsafeMutableRawPointer?, _ options: Int32) -> Int32 {
    guard let callback else { return KeyboardStartError.missingCallback.rawValue }
    // Preflight before any thread exists: callers retry this while permission is missing.
    let plan = tapPlan(accessibility: AXIsProcessTrusted(), listenAccess: CGPreflightListenEventAccess(), listenOnlyRequested: options & 1 != 0)
    if plan.isEmpty { return KeyboardStartError.notPermitted.rawValue }
    return KeyboardTaps.shared.start(KeyboardTap(callback: callback, notice: notice, context: context, plan: plan))
}

/// Returns the tap mode (1 listen-only, 2 intercepting), or -1 for an unknown handle.
@_cdecl("verbic_keyboard_mode")
public func verbic_keyboard_mode(_ handle: Int32) -> Int32 {
    KeyboardTaps.shared.find(handle)?.mode.rawValue ?? -1
}

/// Re-enables a tap the system disabled. Returns 0 when it was enabled, 1 when re-enabled,
/// -2 when it stays disabled, -1 for an unknown handle.
@_cdecl("verbic_keyboard_ensure_enabled")
public func verbic_keyboard_ensure_enabled(_ handle: Int32) -> Int32 {
    KeyboardTaps.shared.find(handle)?.ensureEnabled() ?? -1
}

/// Stops a tap. Once it returns no callback for the handle is running or will run, so the
/// caller may release its context (when called from inside a callback, after that callback
/// returns). Returns 0, or -1 for an unknown handle.
@_cdecl("verbic_keyboard_stop")
public func verbic_keyboard_stop(_ handle: Int32) -> Int32 {
    guard let tap = KeyboardTaps.shared.remove(handle) else { return -1 }
    tap.stop()
    return 0
}

/// Returns 1 when the key code is held in the combined session state, otherwise 0.
@_cdecl("verbic_keyboard_is_down")
public func verbic_keyboard_is_down(_ keyCode: Int32) -> Int32 {
    guard (0...0x7F).contains(keyCode) else { return 0 }
    if keyCode == kVK_Function {
        return fnIsDown(CGEventSource.flagsState(.combinedSessionState).rawValue) ? 1 : 0
    }
    return CGEventSource.keyState(.combinedSessionState, key: CGKeyCode(keyCode)) ? 1 : 0
}

/// Returns the frontmost application's process id, or 0 when unknown. Updated by the main
/// run loop.
@_cdecl("verbic_keyboard_frontmost_pid")
public func verbic_keyboard_frontmost_pid() -> Int32 {
    NSWorkspace.shared.frontmostApplication?.processIdentifier ?? 0
}

/// Returns 1 while some process holds Secure Event Input; taps then miss key events.
@_cdecl("verbic_keyboard_secure_input")
public func verbic_keyboard_secure_input() -> Int32 {
    IsSecureEventInputEnabled() ? 1 : 0
}

// Wake, fast-user-switch and screen lock notifications. NSWorkspace and the distributed
// center both deliver through the main run loop.
final class SessionObservers: @unchecked Sendable {
    static let shared = SessionObservers()
    private struct Observation {
        let callback: KeyboardSessionCallback
        let context: UInt
        let workspace: [NSObjectProtocol]
        let distributed: [NSObjectProtocol]
    }
    // Recursive so a callback may remove its own observer; callbacks run under it.
    private let lock = NSRecursiveLock()
    private var observations: [Int64: Observation] = [:]
    private var nextToken: Int64 = 1

    static let workspaceEvents: [(NSNotification.Name, KeyboardSessionEvent)] = [
        (NSWorkspace.didWakeNotification, .didWake),
        (NSWorkspace.willSleepNotification, .sessionDidResignActive),
        (NSWorkspace.sessionDidBecomeActiveNotification, .sessionDidBecomeActive),
        (NSWorkspace.sessionDidResignActiveNotification, .sessionDidResignActive),
    ]
    static let distributedEvents: [(NSNotification.Name, KeyboardSessionEvent)] = [
        (NSNotification.Name("com.apple.screenIsLocked"), .screenLocked),
        (NSNotification.Name("com.apple.screenIsUnlocked"), .screenUnlocked),
    ]

    func observe(callback: KeyboardSessionCallback, context: UnsafeMutableRawPointer?) -> Int64 {
        lock.lock(); defer { lock.unlock() }
        let token = nextToken
        nextToken += 1
        let workspace = Self.workspaceEvents.map { name, event in
            NSWorkspace.shared.notificationCenter.addObserver(forName: name, object: nil, queue: nil) { _ in
                SessionObservers.shared.deliver(token, event)
            }
        }
        let distributed = Self.distributedEvents.map { name, event in
            DistributedNotificationCenter.default().addObserver(forName: name, object: nil, queue: nil) { _ in
                SessionObservers.shared.deliver(token, event)
            }
        }
        observations[token] = Observation(callback: callback, context: UInt(bitPattern: context), workspace: workspace, distributed: distributed)
        return token
    }

    func unobserve(_ token: Int64) -> Bool {
        lock.lock(); defer { lock.unlock() }
        guard let observation = observations.removeValue(forKey: token) else { return false }
        for observer in observation.workspace { NSWorkspace.shared.notificationCenter.removeObserver(observer) }
        for observer in observation.distributed { DistributedNotificationCenter.default().removeObserver(observer) }
        return true
    }

    func deliver(_ token: Int64, _ event: KeyboardSessionEvent) {
        lock.lock(); defer { lock.unlock() }
        guard let observation = observations[token] else { return }
        observation.callback(UnsafeMutableRawPointer(bitPattern: observation.context), event.rawValue)
    }
}

/// Registers for wake (1), session became active (2) or resigned active (3), screen locked
/// (4) and unlocked (5). Callbacks run on the main thread. Returns a token (> 0), or 0
/// without a callback.
@_cdecl("verbic_keyboard_observe_session")
public func verbic_keyboard_observe_session(_ callback: KeyboardSessionCallback?, _ context: UnsafeMutableRawPointer?) -> Int64 {
    guard let callback else { return 0 }
    return SessionObservers.shared.observe(callback: callback, context: context)
}

/// Removes a session observer. Once it returns no callback for the token is running or will
/// run. Returns 0, or -1 for an unknown token.
@_cdecl("verbic_keyboard_unobserve_session")
public func verbic_keyboard_unobserve_session(_ token: Int64) -> Int32 {
    SessionObservers.shared.unobserve(token) ? 0 : -1
}
