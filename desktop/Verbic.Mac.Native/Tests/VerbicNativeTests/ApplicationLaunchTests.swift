import AppKit
import Carbon
import XCTest
@testable import VerbicNative

private final class OriginalLaunchDelegate: NSObject, NSApplicationDelegate {
    var launches = 0
    func applicationWillFinishLaunching(_ notification: Notification) { launches += 1 }
    func applicationDidFinishLaunching(_ notification: Notification) { launches += 1 }
    func applicationShouldTerminate(_ sender: NSApplication) -> NSApplication.TerminateReply { .terminateCancel }
    func applicationShouldHandleReopen(_ sender: NSApplication, hasVisibleWindows flag: Bool) -> Bool { true }
}

// No NSApplication is created, no delegate is installed in AppKit, no real login service is used.
final class ApplicationLaunchTests: XCTestCase {
    func testLoginEventDefersPresentationAndDoesNotRunAvaloniaActivationCallbacks() {
        let original = OriginalLaunchDelegate()
        let event = NSAppleEventDescriptor(eventClass: AEEventClass(kCoreEventClass), eventID: AEEventID(kAEOpenApplication), targetDescriptor: nil, returnID: AEReturnID(kAutoGenerateReturnID), transactionID: AETransactionID(kAnyTransactionID))
        event.setParam(NSAppleEventDescriptor(enumCode: OSType(keyAELaunchedAsLogInItem)), forKeyword: AEKeyword(keyAEPropData))
        var prepared = false
        var restored = false
        var background: Bool?
        let proxy = ApplicationLaunchDelegate(original: original, event: { event }, prepare: { prepared = true }, restore: { restored = true }, finish: { XCTAssertTrue(restored); background = $0 })
        XCTAssertNil(background)
        proxy.applicationWillFinishLaunching(Notification(name: NSApplication.willFinishLaunchingNotification))
        XCTAssertTrue(prepared)
        XCTAssertNil(background)
        proxy.applicationDidFinishLaunching(Notification(name: NSApplication.didFinishLaunchingNotification))
        XCTAssertEqual(background, true)
        XCTAssertEqual(original.launches, 0)
        // These selectors still reach the same Avalonia delegate, preserving its refusal/reopen behavior.
        let quit = #selector(NSApplicationDelegate.applicationShouldTerminate(_:))
        let reopen = #selector(NSApplicationDelegate.applicationShouldHandleReopen(_:hasVisibleWindows:))
        XCTAssertTrue(proxy.responds(to: quit))
        XCTAssertTrue(proxy.forwardingTarget(for: quit) as AnyObject === original)
        XCTAssertTrue(proxy.forwardingTarget(for: reopen) as AnyObject === original)
    }

    func testManualLaunchWithoutLoginMarkerRemainsManual() {
        let original = OriginalLaunchDelegate()
        var background: Bool?
        let proxy = ApplicationLaunchDelegate(original: original, event: { nil }, prepare: {}, restore: {}, finish: { background = $0 })
        proxy.applicationDidFinishLaunching(Notification(name: NSApplication.didFinishLaunchingNotification))
        XCTAssertEqual(background, false)
    }
}
