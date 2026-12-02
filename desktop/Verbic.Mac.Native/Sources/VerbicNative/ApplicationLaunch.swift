import AppKit
import Carbon

func isLoginLaunch(_ event: NSAppleEventDescriptor?) -> Bool {
    guard let event, event.eventClass == AEEventClass(kCoreEventClass),
          event.eventID == AEEventID(kAEOpenApplication) || event.eventID == AEEventID(kAEReopenApplication) else { return false }
    return event.paramDescriptor(forKeyword: AEKeyword(keyAEPropData))?.enumCodeValue == OSType(keyAELaunchedAsLogInItem)
}

// A temporary decorator, not a replacement application delegate. Keep Avalonia's application
// subclass and forward every non-launch selector (especially quit/termination) unchanged.
// didFinish restores the original before notifying managed code; native teardown therefore
// still sees its own delegate and can release its application events.
final class ApplicationLaunchDelegate: NSObject, NSApplicationDelegate {
    let original: NSObject
    let event: () -> NSAppleEventDescriptor?
    let prepare: () -> Void
    let restore: () -> Void
    let finish: (Bool) -> Void

    init(original: NSObject, event: @escaping () -> NSAppleEventDescriptor?, prepare: @escaping () -> Void, restore: @escaping () -> Void, finish: @escaping (Bool) -> Void) {
        self.original = original; self.event = event; self.prepare = prepare; self.restore = restore; self.finish = finish
    }

    override func responds(to selector: Selector!) -> Bool {
        super.responds(to: selector) || original.responds(to: selector)
    }

    override func forwardingTarget(for selector: Selector!) -> Any? {
        original.responds(to: selector) ? original : super.forwardingTarget(for: selector)
    }

    func applicationWillFinishLaunching(_ notification: Notification) { prepare() }
    func applicationDidFinishLaunching(_ notification: Notification) {
        let background = isLoginLaunch(event())
        restore()
        finish(background)
    }
}

private var launchDelegate: ApplicationLaunchDelegate?

@_cdecl("verbic_launch_observe")
public func verbic_launch_observe(_ callback: AppearanceCallback?, _ context: UnsafeMutableRawPointer?) -> Int32 {
    guard let callback, let original = NSApp.delegate as? NSObject else { return -1 }
    let proxy = ApplicationLaunchDelegate(original: original,
        event: { NSAppleEventManager.shared().currentAppleEvent },
        prepare: {
            // Preserve Avalonia 12.1.5's non-activation launch setup. Both of its activation
            // calls (Dock in willFinish, current app in didFinish) are intentionally omitted.
            UserDefaults.standard.set(false, forKey: "NSFullScreenMenuItemEverywhere")
            NSApp.helpMenu = NSMenu(title: "")
        },
        restore: { verbic_launch_unobserve() },
        finish: { background in callback(context, background ? 1 : 0) })
    launchDelegate = proxy
    NSApp.delegate = proxy
    return 0
}

@_cdecl("verbic_launch_unobserve")
public func verbic_launch_unobserve() {
    if let proxy = launchDelegate {
        NSApp.delegate = proxy.original as? NSApplicationDelegate
        launchDelegate = nil
    }
}

@_cdecl("verbic_launch_is_login_event")
public func verbic_launch_is_login_event() -> Int32 {
    isLoginLaunch(NSAppleEventManager.shared().currentAppleEvent) ? 1 : 0
}
