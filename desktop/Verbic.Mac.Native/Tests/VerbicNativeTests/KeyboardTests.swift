import Carbon.HIToolbox
import CoreGraphics
import XCTest
@testable import VerbicNative

private final class KeyEvents: @unchecked Sendable {
    let lock = NSLock()
    var keys: [(code: Int32, down: Int32, isRepeat: Int32, injected: Int32, intercepting: Int32, flags: UInt64)] = []
    var notices: [Int32] = []
    var result: Int32 = 0
}

private let recordKey: KeyboardCallback = { context, code, down, isRepeat, injected, intercepting, flags in
    let events = Unmanaged<KeyEvents>.fromOpaque(context!).takeUnretainedValue()
    events.lock.lock(); defer { events.lock.unlock() }
    events.keys.append((code, down, isRepeat, injected, intercepting, flags))
    return events.result
}

private let recordNotice: KeyboardNoticeCallback = { context, notice in
    let events = Unmanaged<KeyEvents>.fromOpaque(context!).takeUnretainedValue()
    events.lock.lock(); defer { events.lock.unlock() }
    events.notices.append(notice)
}

private let recordSession: KeyboardSessionCallback = { context, event in
    let events = Unmanaged<KeyEvents>.fromOpaque(context!).takeUnretainedValue()
    events.lock.lock(); defer { events.lock.unlock() }
    events.notices.append(event)
}

// No test creates a tap, posts an event or prompts: events are built locally and handed
// straight to the handler, and only permission-free queries are exported to callers.
final class KeyboardTests: XCTestCase {
    let control = CGEventFlags.maskControl.rawValue
    let option = CGEventFlags.maskAlternate.rawValue
    let shift = CGEventFlags.maskShift.rawValue
    let command = CGEventFlags.maskCommand.rawValue

    func testDeviceBitsGiveDirectionForEachSide() {
        let cases: [(Int, UInt64, UInt64)] = [
            (kVK_Control, control, DeviceModifier.leftControl), (kVK_RightControl, control, DeviceModifier.rightControl),
            (kVK_Option, option, DeviceModifier.leftOption), (kVK_RightOption, option, DeviceModifier.rightOption),
            (kVK_Shift, shift, DeviceModifier.leftShift), (kVK_RightShift, shift, DeviceModifier.rightShift),
            (kVK_Command, command, DeviceModifier.leftCommand), (kVK_RightCommand, command, DeviceModifier.rightCommand),
        ]
        for (code, generic, device) in cases {
            XCTAssertEqual(modifierTransition(keyCode: code, flags: generic | device, wasDown: false), true, "key \(code) down")
            XCTAssertEqual(modifierTransition(keyCode: code, flags: 0, wasDown: true), false, "key \(code) up")
        }
    }

    func testReleasingOneSideWhileTheOtherIsHeld() {
        // Right Option released while left Option stays down: the generic bit remains set.
        XCTAssertEqual(modifierTransition(keyCode: kVK_RightOption, flags: option | DeviceModifier.leftOption, wasDown: true), false)
        // Left Option pressed while right Option is already held.
        XCTAssertEqual(modifierTransition(keyCode: kVK_Option, flags: option | DeviceModifier.leftOption | DeviceModifier.rightOption, wasDown: false), true)
        // Other modifier families do not affect the decision.
        XCTAssertEqual(modifierTransition(keyCode: kVK_RightControl, flags: control | DeviceModifier.rightControl | option | DeviceModifier.leftOption, wasDown: false), true)
        XCTAssertEqual(modifierTransition(keyCode: kVK_RightControl, flags: option | DeviceModifier.leftOption, wasDown: true), false)
    }

    func testGenericOnlyFlagsFallBackToTrackedState() {
        XCTAssertEqual(modifierTransition(keyCode: kVK_RightShift, flags: shift, wasDown: false), true)
        XCTAssertEqual(modifierTransition(keyCode: kVK_RightShift, flags: shift, wasDown: true), false)
        XCTAssertEqual(modifierTransition(keyCode: kVK_RightShift, flags: 0, wasDown: false), false)
    }

    func testCapsLockIgnoredFnReportedOthersIgnored() {
        XCTAssertNil(modifierTransition(keyCode: kVK_CapsLock, flags: CGEventFlags.maskAlphaShift.rawValue, wasDown: false))
        XCTAssertNil(modifierTransition(keyCode: kVK_CapsLock, flags: 0, wasDown: true))
        XCTAssertEqual(modifierTransition(keyCode: kVK_Function, flags: CGEventFlags.maskSecondaryFn.rawValue, wasDown: false), true)
        XCTAssertEqual(modifierTransition(keyCode: kVK_Function, flags: 0, wasDown: true), false)
        XCTAssertNil(modifierTransition(keyCode: kVK_Space, flags: control, wasDown: false))
        XCTAssertNil(modifierTransition(keyCode: -1, flags: 0, wasDown: false))
    }

    func testInjectionFlags() {
        let hid = Int64(CGEventSourceStateID.hidSystemState.rawValue)
        XCTAssertEqual(injectionFlags(userData: 0, sourcePid: 0, ownPid: 42, sourceStateID: hid), [])
        XCTAssertEqual(injectionFlags(userData: 0, sourcePid: 7, ownPid: 42, sourceStateID: hid), [])
        XCTAssertEqual(injectionFlags(userData: verbicSyntheticEventTag, sourcePid: 42, ownPid: 42, sourceStateID: hid), [.tagged, .ownProcess])
        XCTAssertEqual(injectionFlags(userData: 0, sourcePid: 7, ownPid: 42, sourceStateID: 0), [.synthetic])
        XCTAssertEqual(verbicSyntheticEventTag, 0x4B50534B)
    }

    func testTapPlanNeedsPermissionForEveryKind() {
        XCTAssertEqual(tapPlan(accessibility: true, listenAccess: true, listenOnlyRequested: false), [.intercepting, .listenOnly])
        XCTAssertEqual(tapPlan(accessibility: true, listenAccess: false, listenOnlyRequested: false), [.intercepting, .listenOnly])
        XCTAssertEqual(tapPlan(accessibility: false, listenAccess: true, listenOnlyRequested: false), [.listenOnly])
        XCTAssertEqual(tapPlan(accessibility: true, listenAccess: true, listenOnlyRequested: true), [.listenOnly])
        XCTAssertEqual(tapPlan(accessibility: false, listenAccess: false, listenOnlyRequested: false), [])
    }

    // Compare without reflecting over the event: the tests' events are short-lived temporaries.
    private func passes(_ result: Unmanaged<CGEvent>?) -> Bool { result != nil }

    private func makeTap(_ events: KeyEvents) -> KeyboardTap {
        KeyboardTap(callback: recordKey, notice: recordNotice, context: Unmanaged.passUnretained(events).toOpaque(), plan: [.intercepting, .listenOnly])
    }

    private func keyEvent(_ code: Int, down: Bool, flags: CGEventFlags = []) -> CGEvent {
        let event = CGEvent(keyboardEventSource: nil, virtualKey: CGKeyCode(code), keyDown: down)!
        event.flags = flags
        return event
    }

    private func flagsEvent(_ code: Int, _ flags: UInt64) -> CGEvent {
        let event = keyEvent(code, down: true)
        event.type = .flagsChanged
        event.flags = CGEventFlags(rawValue: flags)
        return event
    }

    func testHandlerReportsKeysAndSwallowsOnlyWhenIntercepting() {
        let events = KeyEvents()
        let tap = makeTap(events)
        events.result = 1
        XCTAssertTrue(passes(tap.handle(.keyDown, keyEvent(kVK_Space, down: true, flags: [.maskControl, .maskAlternate]))), "listen-only passes")
        tap.mode = .intercepting
        XCTAssertFalse(passes(tap.handle(.keyDown, keyEvent(kVK_Space, down: true))), "intercepting swallows")
        events.result = 0
        let repeated = keyEvent(kVK_Space, down: true)
        repeated.setIntegerValueField(.keyboardEventAutorepeat, value: 1)
        XCTAssertTrue(passes(tap.handle(.keyDown, repeated)))
        XCTAssertTrue(passes(tap.handle(.keyUp, keyEvent(kVK_Space, down: false))))
        XCTAssertEqual(events.keys.map(\.code), [Int32(kVK_Space), Int32(kVK_Space), Int32(kVK_Space), Int32(kVK_Space)])
        XCTAssertEqual(events.keys.map(\.down), [1, 1, 1, 0])
        XCTAssertEqual(events.keys.map(\.isRepeat), [0, 0, 1, 0])
        XCTAssertEqual(events.keys.map(\.intercepting), [0, 1, 1, 1])
        XCTAssertEqual(events.keys[0].flags & (control | option), control | option)
    }

    func testHandlerTracksModifierSidesAndInjection() {
        let events = KeyEvents()
        let tap = makeTap(events)
        _ = tap.handle(.flagsChanged, flagsEvent(kVK_RightOption, option | DeviceModifier.rightOption))
        _ = tap.handle(.flagsChanged, flagsEvent(kVK_CapsLock, CGEventFlags.maskAlphaShift.rawValue))
        _ = tap.handle(.flagsChanged, flagsEvent(kVK_RightOption, 0))
        let tagged = keyEvent(kVK_ANSI_A, down: true)
        tagged.setIntegerValueField(.eventSourceUserData, value: verbicSyntheticEventTag)
        _ = tap.handle(.keyDown, tagged)
        XCTAssertEqual(events.keys.map(\.code), [Int32(kVK_RightOption), Int32(kVK_RightOption), Int32(kVK_ANSI_A)], "Caps Lock is not reported")
        XCTAssertEqual(events.keys.map(\.down), [1, 0, 1])
        XCTAssertTrue(KeyboardInjection(rawValue: events.keys[2].injected).contains(.tagged))
        // An event built in this process is never mistaken for hardware input.
        XCTAssertFalse(KeyboardInjection(rawValue: events.keys[0].injected).isEmpty)
    }

    func testStoppedHandlerNeverCallsBack() {
        let events = KeyEvents()
        let tap = makeTap(events)
        tap.mode = .intercepting
        events.result = 1
        tap.stop()
        XCTAssertTrue(passes(tap.handle(.keyDown, keyEvent(kVK_Space, down: true))))
        XCTAssertTrue(events.keys.isEmpty)
        XCTAssertEqual(tap.ensureEnabled(), -2)
    }

    func testExportedArgumentChecksNeedNoPermission() {
        XCTAssertEqual(verbic_keyboard_start(nil, nil, nil, 0), KeyboardStartError.missingCallback.rawValue)
        XCTAssertEqual(verbic_keyboard_stop(Int32.max), -1)
        XCTAssertEqual(verbic_keyboard_mode(Int32.max), -1)
        XCTAssertEqual(verbic_keyboard_ensure_enabled(Int32.max), -1)
        XCTAssertEqual(verbic_keyboard_is_down(-1), 0)
        XCTAssertEqual(verbic_keyboard_is_down(0x80), 0)
        XCTAssertTrue([0, 1].contains(verbic_keyboard_secure_input()))
        XCTAssertGreaterThanOrEqual(verbic_keyboard_frontmost_pid(), 0)
    }

    func testSessionObserverDeliversUntilRemoved() {
        XCTAssertEqual(verbic_keyboard_observe_session(nil, nil), 0)
        XCTAssertEqual(verbic_keyboard_unobserve_session(Int64.max), -1)
        let events = KeyEvents()
        let token = verbic_keyboard_observe_session(recordSession, Unmanaged.passUnretained(events).toOpaque())
        XCTAssertGreaterThan(token, 0)
        SessionObservers.shared.deliver(token, .didWake)
        SessionObservers.shared.deliver(token, .screenUnlocked)
        XCTAssertEqual(events.notices, [1, 5])
        XCTAssertEqual(verbic_keyboard_unobserve_session(token), 0)
        SessionObservers.shared.deliver(token, .didWake)
        XCTAssertEqual(events.notices, [1, 5])
    }

    func testSessionNotificationReachesMainThread() {
        // NSWorkspace's center is in-process: posting here reaches only this test's observers.
        let events = KeyEvents()
        let token = verbic_keyboard_observe_session(recordSession, Unmanaged.passUnretained(events).toOpaque())
        defer { _ = verbic_keyboard_unobserve_session(token) }
        let delivered = expectation(forNotification: NSWorkspace.didWakeNotification, object: nil, notificationCenter: NSWorkspace.shared.notificationCenter)
        NSWorkspace.shared.notificationCenter.post(name: NSWorkspace.didWakeNotification, object: nil)
        wait(for: [delivered], timeout: 2)
        XCTAssertEqual(events.notices, [KeyboardSessionEvent.didWake.rawValue])
    }
}
