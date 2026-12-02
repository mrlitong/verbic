import AppKit
import XCTest
@testable import VerbicNative

// Windows are created deferred and never ordered in, so nothing appears on screen and the
// window server is not asked for a window. Nothing here posts events or reads other apps.
final class WindowLevelTests: XCTestCase {
    private func makeWindow() -> NSWindow {
        let window = NSWindow(contentRect: NSRect(x: 0, y: 0, width: 140, height: 58), styleMask: [.borderless],
                              backing: .buffered, defer: true)
        window.isReleasedWhenClosed = false
        // Avalonia's WindowImpl starts with this behavior; the panel must replace it.
        window.collectionBehavior = [.fullScreenPrimary, .managed, .participatesInCycle]
        return window
    }

    private func handle(_ window: NSWindow) -> UnsafeMutableRawPointer {
        Unmanaged.passUnretained(window).toOpaque()
    }

    func testFloatingPanelJoinsAllSpacesWithoutActivationOrKey() {
        let window = makeWindow()
        let applied = verbic_window_make_floating_panel(handle(window))
        XCTAssertEqual(applied, windowAppliedAllSpaces | windowAppliedNoActivation | windowAppliedNoKey)
        let behavior = window.collectionBehavior
        XCTAssertTrue(behavior.isSuperset(of: floatingPanelBehavior))
        XCTAssertTrue(behavior.isDisjoint(with: floatingPanelConflicts))
        XCTAssertEqual(windowFlag(window, "_preventsActivation"), true)
        XCTAssertFalse(window.canBecomeKey)
        XCTAssertFalse(window.hidesOnDeactivate)
        XCTAssertFalse(window.isVisible)
    }

    func testFloatingPanelIsIdempotentAndKeepsOtherBehavior() {
        let window = makeWindow()
        window.collectionBehavior.insert(.fullScreenAllowsTiling)
        XCTAssertGreaterThan(verbic_window_make_floating_panel(handle(window)), 0)
        let first = window.collectionBehavior
        XCTAssertEqual(verbic_window_make_floating_panel(handle(window)), windowAppliedAllSpaces | windowAppliedNoActivation | windowAppliedNoKey)
        XCTAssertEqual(window.collectionBehavior, first)
        XCTAssertTrue(first.contains(.fullScreenAllowsTiling))
    }

    func testFloatingPanelCanJoinOtherApplicationsFullScreenSpaces() {
        // A regular Avalonia NSWindow needs the cross-application role as well as the
        // Spaces flags. Check the AppKit readback without ever ordering the window in.
        for role: NSWindow.CollectionBehavior in [[], .primary, .auxiliary] {
            let window = makeWindow()
            window.level = .floating
            window.collectionBehavior.formUnion(role)
            XCTAssertEqual(verbic_window_make_floating_panel(handle(window)), 7)
            XCTAssertTrue(window.collectionBehavior.contains(.canJoinAllApplications))
            XCTAssertTrue(window.collectionBehavior.isDisjoint(with: [.primary, .auxiliary]))
            XCTAssertTrue(window.collectionBehavior.isSuperset(of:
                [.canJoinAllSpaces, .fullScreenAuxiliary, .stationary, .ignoresCycle]))
            XCTAssertEqual(window.level, .floating)
            XCTAssertEqual(windowFlag(window, "_preventsActivation"), true)
            XCTAssertFalse(window.canBecomeKey)
            XCTAssertFalse(window.isVisible)
            XCTAssertEqual(verbic_window_make_floating_panel(handle(window)), 7)
            XCTAssertTrue(window.collectionBehavior.contains(.canJoinAllApplications))
        }
    }

    func testRejectsMissingOrForeignHandles() {
        XCTAssertEqual(verbic_window_make_floating_panel(nil), -1)
        let notAWindow = NSObject()
        XCTAssertEqual(verbic_window_make_floating_panel(Unmanaged.passUnretained(notAWindow).toOpaque()), -1)
        XCTAssertNil(verbic_window_describe(nil))
    }

    func testRejectsCallsOffTheMainThread() {
        let window = makeWindow()
        let pointer = handle(window)
        let done = expectation(description: "background call")
        let result = Locked<Int32>(0)
        Thread.detachNewThread {
            result.value = verbic_window_make_floating_panel(pointer)
            done.fulfill()
        }
        wait(for: [done], timeout: 5)
        XCTAssertEqual(result.value, -2)
    }

    func testDescribeReportsPanelState() throws {
        let window = makeWindow()
        window.level = .floating
        _ = verbic_window_make_floating_panel(handle(window))
        let pointer = try XCTUnwrap(verbic_window_describe(handle(window)))
        defer { verbic_free(pointer) }
        let json = try XCTUnwrap(JSONSerialization.jsonObject(with: Data(String(cString: pointer).utf8)) as? [String: Any])
        XCTAssertEqual(json["level"] as? Int, NSWindow.Level.floating.rawValue)
        XCTAssertEqual(json["collectionBehavior"] as? UInt, window.collectionBehavior.rawValue)
        XCTAssertEqual(json["isKeyWindow"] as? Bool, false)
        XCTAssertEqual(json["canBecomeKey"] as? Bool, false)
        XCTAssertEqual(json["preventsActivation"] as? Bool, true)
        XCTAssertEqual(json["isVisible"] as? Bool, false)
        XCTAssertEqual((json["frame"] as? [Double])?.count, 4)
    }

    func testCursorLocationUsesTopLeftOrigin() {
        var x = -1.0, y = -1.0
        guard let primary = NSScreen.screens.first else {
            XCTAssertEqual(verbic_window_cursor_location(&x, &y), -1)
            return
        }
        XCTAssertEqual(verbic_window_cursor_location(&x, &y), 0)
        XCTAssertEqual(y, primary.frame.maxY - NSEvent.mouseLocation.y, accuracy: 50)
        XCTAssertEqual(verbic_window_cursor_location(nil, &y), -1)
    }
}

private final class Locked<Value>: @unchecked Sendable {
    private let lock = NSLock()
    private var stored: Value
    init(_ value: Value) { stored = value }
    var value: Value {
        get { lock.lock(); defer { lock.unlock() }; return stored }
        set { lock.lock(); stored = newValue; lock.unlock() }
    }
}
