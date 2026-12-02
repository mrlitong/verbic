import AppKit
import ApplicationServices

// Text delivery: frontmost application, focused element inspection, pasteboard borrowing and
// the synthetic Command+V. Every decision about when to paste stays in C#.
// Pasteboard functions take a pasteboard name; NULL or "" means the general pasteboard, so
// tests can use private named pasteboards without touching the user's clipboard.

/// Marks events posted by Verbic so the keyboard listener can ignore them (same value as Windows).
let inputSyntheticTag: Int64 = 0x4B50534B

/// Bounds every accessibility round trip so an unresponsive target cannot stall delivery.
let inputMessagingTimeout: Float = 0.5

let transientPasteboardType = NSPasteboard.PasteboardType("org.nspasteboard.TransientType")

// MARK: Frontmost application

// A failed AX inspection is normally allowed to paste. A locked GUI session or the
// login window must instead look like an absent target, including at the final PID check.
func acceptsPasteTarget(bundleId: String?, session: [String: Any]?) -> Bool {
    guard let session, session[kCGSessionLoginDoneKey] as? Bool == true else { return false }
    return bundleId != "com.apple.loginwindow" && session["CGSSessionScreenIsLocked"] as? Bool != true
}

private func frontmostPasteTarget() -> NSRunningApplication? {
    guard let app = NSWorkspace.shared.frontmostApplication,
          acceptsPasteTarget(bundleId: app.bundleIdentifier, session: CGSessionCopyCurrentDictionary() as? [String: Any])
    else { return nil }
    return app
}

/// Writes the frontmost application's pid, bundle id and localized name (release strings with
/// verbic_free). Returns 0, 1 when there is no frontmost application, 2 when it has already
/// terminated, or -1 for a missing pid pointer. Values refresh on the main run loop.
@_cdecl("verbic_input_frontmost")
public func verbic_input_frontmost(
    _ pid: UnsafeMutablePointer<Int32>?,
    _ bundleId: UnsafeMutablePointer<UnsafeMutablePointer<CChar>?>?,
    _ name: UnsafeMutablePointer<UnsafeMutablePointer<CChar>?>?
) -> Int32 {
    guard let pid else { return -1 }
    pid.pointee = 0
    bundleId?.pointee = nil
    name?.pointee = nil
    guard let app = frontmostPasteTarget() else { return 1 }
    pid.pointee = app.processIdentifier
    bundleId?.pointee = app.bundleIdentifier.flatMap(makeCString)
    name?.pointee = app.localizedName.flatMap(makeCString)
    return app.isTerminated || (kill(app.processIdentifier, 0) != 0 && errno == ESRCH) ? 2 : 0
}

/// Returns the frontmost application's pid, or 0 when there is none.
@_cdecl("verbic_input_frontmost_pid")
public func verbic_input_frontmost_pid() -> Int32 {
    frontmostPasteTarget()?.processIdentifier ?? 0
}

// MARK: Chromium and Electron targets

// Chromium only builds its accessibility tree once an assistive client asks for it.
let chromiumBundlePrefixes = [
    "com.google.chrome", "com.microsoft.edgemac", "com.brave.browser", "company.thebrowser.",
    "com.vivaldi.vivaldi", "com.operasoftware.opera", "org.chromium.", "com.microsoft.vscode",
    "com.todesktop.", "com.electron.",
]
let chromiumFrameworkNames: Set<String> = ["Electron Framework.framework", "Chromium Embedded Framework.framework"]
let chromiumResourceFiles = ["chrome_100_percent.pak", "resources.pak"]

func isChromiumLike(bundleId: String?, evidence: [String]) -> Bool {
    if !evidence.isEmpty { return true }
    guard let id = bundleId?.lowercased(), !id.isEmpty else { return false }
    return chromiumBundlePrefixes.contains { prefix in
        prefix.hasSuffix(".") ? id.hasPrefix(prefix) : id == prefix || id.hasPrefix(prefix + ".")
    }
}

/// Names of frameworks that are Electron or CEF, or that ship Chromium resource packs
/// (Chrome, Edge, Brave and Chromium-based shells name them "<Product> Framework.framework").
func chromiumEvidence(frameworksDirectory: URL) -> [String] {
    let files = FileManager.default
    guard let names = try? files.contentsOfDirectory(atPath: frameworksDirectory.path) else { return [] }
    return names.filter { $0.hasSuffix(".framework") }.sorted().filter { name in
        if chromiumFrameworkNames.contains(name) { return true }
        let resources = frameworksDirectory.appendingPathComponent(name).appendingPathComponent("Resources")
        return chromiumResourceFiles.contains { files.fileExists(atPath: resources.appendingPathComponent($0).path) }
    }
}

func isChromiumLike(bundleId: String?, bundleURL: URL?) -> Bool {
    let frameworks = bundleURL?.appendingPathComponent("Contents/Frameworks")
    return isChromiumLike(bundleId: bundleId, evidence: frameworks.map { chromiumEvidence(frameworksDirectory: $0) } ?? [])
}

/// Returns 1 when the bundle id or the bundle at `bundlePath` (may be NULL) is Chromium or Electron.
@_cdecl("verbic_input_is_chromium_like")
public func verbic_input_is_chromium_like(_ bundleId: UnsafePointer<CChar>?, _ bundlePath: UnsafePointer<CChar>?) -> Int32 {
    let url = readCString(bundlePath).flatMap { $0.isEmpty ? nil : URL(fileURLWithPath: $0) }
    return isChromiumLike(bundleId: readCString(bundleId), bundleURL: url) ? 1 : 0
}

// MARK: Focused element

struct FocusFlags: OptionSet {
    let rawValue: Int32
    static let element = FocusFlags(rawValue: 1 << 0)
    static let enabled = FocusFlags(rawValue: 1 << 1)
    static let secure = FocusFlags(rawValue: 1 << 2)
    static let editable = FocusFlags(rawValue: 1 << 3)
    static let focused = FocusFlags(rawValue: 1 << 4)
    static let blocked = FocusFlags(rawValue: 1 << 5)
    static let chromiumLike = FocusFlags(rawValue: 1 << 6)
    static let manualAccessibility = FocusFlags(rawValue: 1 << 7)
    static let enhancedInterface = FocusFlags(rawValue: 1 << 8)
    static let enhancedRestored = FocusFlags(rawValue: 1 << 9)
    static let valueSettable = FocusFlags(rawValue: 1 << 10)
    static let editableAncestor = FocusFlags(rawValue: 1 << 11)
}

struct FocusFacts {
    var role: String?
    var subrole: String?
    var enabled: Bool?
    var focused: Bool?
    var valueSettable = false
    var editableAncestor = false
}

let editableRoles: Set<String> = ["AXTextField", "AXTextArea", "AXComboBox"]

/// Mirrors the Windows rules: password and disabled elements block delivery; a text role with
/// a settable value (ValuePattern) or an element inside an editable web region (TextPattern)
/// with keyboard focus is editable. Other writable elements, such as table cells or renamable
/// items, are not editors. Missing AXEnabled/AXFocused attributes count as true because the
/// element is the application's focused element.
func classifyFocus(_ facts: FocusFacts) -> FocusFlags {
    var flags: FocusFlags = .element
    let enabled = facts.enabled ?? true
    let focused = facts.focused ?? true
    let secure = facts.role == "AXSecureTextField" || facts.subrole == "AXSecureTextField"
    if enabled { flags.insert(.enabled) }
    if focused { flags.insert(.focused) }
    if secure { flags.insert(.secure) }
    if facts.valueSettable { flags.insert(.valueSettable) }
    if facts.editableAncestor { flags.insert(.editableAncestor) }
    if secure || !enabled { flags.insert(.blocked); return flags }
    let textEditor = facts.role.map(editableRoles.contains) == true && facts.valueSettable
    if focused && (textEditor || facts.editableAncestor) { flags.insert(.editable) }
    return flags
}

/// Exposes classifyFocus for the C# self-test. Tri-state values: -1 missing, 0 false, 1 true.
@_cdecl("verbic_input_classify_focus")
public func verbic_input_classify_focus(
    _ role: UnsafePointer<CChar>?, _ subrole: UnsafePointer<CChar>?,
    _ enabled: Int32, _ focused: Int32, _ valueSettable: Int32, _ editableAncestor: Int32
) -> Int32 {
    func tri(_ value: Int32) -> Bool? { value < 0 ? nil : value != 0 }
    return classifyFocus(FocusFacts(role: readCString(role), subrole: readCString(subrole), enabled: tri(enabled),
                                    focused: tri(focused), valueSettable: valueSettable != 0,
                                    editableAncestor: editableAncestor != 0)).rawValue
}

func axValue(_ element: AXUIElement, _ attribute: String) -> (AXError, CFTypeRef?) {
    var value: CFTypeRef?
    let status = AXUIElementCopyAttributeValue(element, attribute as CFString, &value)
    return (status, value)
}

func axString(_ element: AXUIElement, _ attribute: String) -> String? {
    let (status, value) = axValue(element, attribute)
    guard status == .success, let value, CFGetTypeID(value) == CFStringGetTypeID() else { return nil }
    return (value as! CFString) as String
}

func axBool(_ element: AXUIElement, _ attribute: String) -> Bool? {
    let (status, value) = axValue(element, attribute)
    guard status == .success, let value, CFGetTypeID(value) == CFBooleanGetTypeID() else { return nil }
    return CFBooleanGetValue((value as! CFBoolean))
}

func axSet(_ element: AXUIElement, _ attribute: String, _ value: Bool) -> Bool {
    AXUIElementSetAttributeValue(element, attribute as CFString, value ? kCFBooleanTrue : kCFBooleanFalse) == .success
}

func readFocus(_ app: AXUIElement) -> (AXError, AXUIElement?, FocusFacts) {
    let (status, value) = axValue(app, kAXFocusedUIElementAttribute)
    guard status == .success else { return (status, nil, FocusFacts()) }
    guard let value, CFGetTypeID(value) == AXUIElementGetTypeID() else { return (.noValue, nil, FocusFacts()) }
    let element = value as! AXUIElement
    AXUIElementSetMessagingTimeout(element, inputMessagingTimeout)
    var settable = DarwinBoolean(false)
    let settableStatus = AXUIElementIsAttributeSettable(element, kAXValueAttribute as CFString, &settable)
    // Chromium and WebKit expose the editable root of contenteditable regions here.
    let (ancestorStatus, ancestor) = axValue(element, "AXEditableAncestor")
    let facts = FocusFacts(
        role: axString(element, kAXRoleAttribute), subrole: axString(element, kAXSubroleAttribute),
        enabled: axBool(element, kAXEnabledAttribute), focused: axBool(element, kAXFocusedAttribute),
        valueSettable: settableStatus == .success && settable.boolValue,
        editableAncestor: ancestorStatus == .success && ancestor != nil)
    return (.success, element, facts)
}

/// Inspects the focused element of application `pid` and writes FocusFlags, the role and the
/// subrole (release with verbic_free). Returns the AXError value: 0 on success,
/// kAXErrorAPIDisabled without Accessibility trust, kAXErrorNoValue without a focused element.
/// With `enhance` set, Chromium and Electron applications are first asked to build their
/// accessibility tree: AXManualAccessibility (no side effects, left on), otherwise
/// AXEnhancedUserInterface, which is switched back off after reading when Verbic turned it on.
@_cdecl("verbic_input_focus")
public func verbic_input_focus(
    _ pid: Int32,
    _ enhance: Int32,
    _ flags: UnsafeMutablePointer<Int32>?,
    _ role: UnsafeMutablePointer<UnsafeMutablePointer<CChar>?>?,
    _ subrole: UnsafeMutablePointer<UnsafeMutablePointer<CChar>?>?
) -> Int32 {
    guard let flags else { return AXError.illegalArgument.rawValue }
    flags.pointee = 0
    role?.pointee = nil
    subrole?.pointee = nil
    guard pid > 0 else { return AXError.illegalArgument.rawValue }

    let app = AXUIElementCreateApplication(pid)
    AXUIElementSetMessagingTimeout(app, inputMessagingTimeout)
    var extra: FocusFlags = []
    var switchedOn = false, restoreEnhanced = false
    if enhance != 0, let running = NSRunningApplication(processIdentifier: pid),
       isChromiumLike(bundleId: running.bundleIdentifier, bundleURL: running.bundleURL) {
        extra.insert(.chromiumLike)
        if axBool(app, "AXManualAccessibility") == true {
            extra.insert(.manualAccessibility)
        } else if axSet(app, "AXManualAccessibility", true) {
            extra.insert(.manualAccessibility)
            switchedOn = true
        } else if axBool(app, "AXEnhancedUserInterface") != true, axSet(app, "AXEnhancedUserInterface", true) {
            extra.insert(.enhancedInterface)
            switchedOn = true
            restoreEnhanced = true
        }
    }

    var (status, _, facts) = readFocus(app)
    // A freshly enabled tree may not report focus on the first query.
    if status != .success, switchedOn {
        usleep(100_000)
        (status, _, facts) = readFocus(app)
    }
    if restoreEnhanced, axSet(app, "AXEnhancedUserInterface", false) { extra.insert(.enhancedRestored) }

    guard status == .success else { flags.pointee = extra.rawValue; return status.rawValue }
    flags.pointee = classifyFocus(facts).union(extra).rawValue
    role?.pointee = facts.role.flatMap(makeCString)
    subrole?.pointee = facts.subrole.flatMap(makeCString)
    return 0
}

// MARK: Pasteboard

func pasteboard(_ name: UnsafePointer<CChar>?) -> NSPasteboard {
    guard let name = readCString(name), !name.isEmpty else { return .general }
    return NSPasteboard(name: NSPasteboard.Name(name))
}

func isNamedPasteboard(_ name: UnsafePointer<CChar>?) -> Bool {
    guard let name = readCString(name) else { return false }
    return !name.isEmpty && name != NSPasteboard.Name.general.rawValue
}

/// Readable item data, materialized before replacing the pasteboard.
final class PasteboardSnapshot {
    let items: [[(NSPasteboard.PasteboardType, Data)]]
    let complete: Bool
    init(items: [[(NSPasteboard.PasteboardType, Data)]], complete: Bool = true) { self.items = items; self.complete = complete }

    /// Skip unfulfilled promises; delivery takes priority over preserving unreadable formats.
    static func take(_ board: NSPasteboard) -> PasteboardSnapshot? {
        guard let items = board.pasteboardItems else { return nil }
        var copied: [[(NSPasteboard.PasteboardType, Data)]] = []
        var complete = true
        for item in items {
            var entries: [(NSPasteboard.PasteboardType, Data)] = []
            for type in item.types {
                guard let data = item.data(forType: type) else { complete = false; continue }
                entries.append((type, data))
            }
            if !entries.isEmpty { copied.append(entries) }
        }
        return PasteboardSnapshot(items: copied, complete: complete)
    }

    func matches(_ other: PasteboardSnapshot) -> Bool {
        items.count == other.items.count && zip(items, other.items).allSatisfy { left, right in
            left.count == right.count && zip(left, right).allSatisfy { $0.0 == $1.0 && $0.1 == $1.1 }
        }
    }

    /// Returns the change count owned by the restore, or -1.
    func restore(to board: NSPasteboard) -> Int {
        let count = board.clearContents()
        if items.isEmpty { return count }
        var objects: [NSPasteboardItem] = []
        for entries in items {
            let item = NSPasteboardItem()
            for (type, data) in entries {
                guard item.setData(data, forType: type) else { return -1 }
            }
            objects.append(item)
        }
        return board.writeObjects(objects) ? count : -1
    }
}

/// Returns the pasteboard's change count.
@_cdecl("verbic_input_pasteboard_change_count")
public func verbic_input_pasteboard_change_count(_ name: UnsafePointer<CChar>?) -> Int {
    pasteboard(name).changeCount
}

/// Returns an opaque snapshot (release with verbic_input_pasteboard_snapshot_free), or NULL
/// when the pasteboard itself cannot be read. Individual unreadable types are skipped.
@_cdecl("verbic_input_pasteboard_snapshot")
public func verbic_input_pasteboard_snapshot(_ name: UnsafePointer<CChar>?) -> UnsafeMutableRawPointer? {
    guard let snapshot = PasteboardSnapshot.take(pasteboard(name)) else { return nil }
    return Unmanaged.passRetained(snapshot).toOpaque()
}

func snapshotObject(_ pointer: UnsafeMutableRawPointer?) -> PasteboardSnapshot? {
    pointer.map { Unmanaged<PasteboardSnapshot>.fromOpaque($0).takeUnretainedValue() }
}

@_cdecl("verbic_input_pasteboard_snapshot_free")
public func verbic_input_pasteboard_snapshot_free(_ snapshot: UnsafeMutableRawPointer?) {
    guard let snapshot else { return }
    Unmanaged<PasteboardSnapshot>.fromOpaque(snapshot).release()
}

/// Whether every advertised format was readable.
@_cdecl("verbic_input_pasteboard_snapshot_complete")
public func verbic_input_pasteboard_snapshot_complete(_ snapshot: UnsafeMutableRawPointer?) -> Int32 {
    snapshotObject(snapshot)?.complete == true ? 1 : 0
}

/// Returns the number of readable items, or -1 for NULL.
@_cdecl("verbic_input_pasteboard_snapshot_items")
public func verbic_input_pasteboard_snapshot_items(_ snapshot: UnsafeMutableRawPointer?) -> Int32 {
    snapshotObject(snapshot).map { Int32($0.items.count) } ?? -1
}

/// Returns 1 when both snapshots hold the same items, types and data in the same order.
@_cdecl("verbic_input_pasteboard_snapshot_equal")
public func verbic_input_pasteboard_snapshot_equal(_ left: UnsafeMutableRawPointer?, _ right: UnsafeMutableRawPointer?) -> Int32 {
    guard let left = snapshotObject(left), let right = snapshotObject(right) else { return 0 }
    return left.matches(right) ? 1 : 0
}

/// Replaces the pasteboard with the snapshot. Returns the change count owned by the restore, or -1.
@_cdecl("verbic_input_pasteboard_restore")
public func verbic_input_pasteboard_restore(_ name: UnsafePointer<CChar>?, _ snapshot: UnsafeMutableRawPointer?) -> Int {
    guard let snapshot = snapshotObject(snapshot) else { return -1 }
    return snapshot.restore(to: pasteboard(name))
}

/// Replaces the pasteboard with plain text marked transient so clipboard managers skip it.
/// *changeCount receives the change count owned by this write (set once the pasteboard was
/// cleared, even if the write then failed). Returns 0, or -1 when the write failed.
@_cdecl("verbic_input_pasteboard_write_text")
public func verbic_input_pasteboard_write_text(
    _ name: UnsafePointer<CChar>?, _ text: UnsafePointer<CChar>?, _ changeCount: UnsafeMutablePointer<Int>?
) -> Int32 {
    changeCount?.pointee = -1
    guard let text = readCString(text) else { return -1 }
    let board = pasteboard(name)
    let count = board.clearContents()
    changeCount?.pointee = count
    let item = NSPasteboardItem()
    guard item.setString(text, forType: .string), item.setData(Data(), forType: transientPasteboardType),
          board.writeObjects([item]) else { return -1 }
    return 0
}

/// Test helper: plain text of a named pasteboard (release with verbic_free). Refuses the
/// general pasteboard and returns NULL for it.
@_cdecl("verbic_input_pasteboard_read_text")
public func verbic_input_pasteboard_read_text(_ name: UnsafePointer<CChar>?) -> UnsafeMutablePointer<CChar>? {
    guard isNamedPasteboard(name) else { return nil }
    return pasteboard(name).string(forType: .string).flatMap(makeCString)
}

/// Test helper: releases a named pasteboard. Returns 0, or -1 for the general pasteboard.
@_cdecl("verbic_input_pasteboard_release")
public func verbic_input_pasteboard_release(_ name: UnsafePointer<CChar>?) -> Int32 {
    guard isNamedPasteboard(name) else { return -1 }
    pasteboard(name).releaseGlobally()
    return 0
}

// MARK: Keyboard

let commandKeyCode: CGKeyCode = 0x37  // kVK_Command
let vKeyCode: CGKeyCode = 0x09        // kVK_ANSI_V

/// Value written to kCGEventSourceUserData on every event Verbic posts.
@_cdecl("verbic_input_synthetic_tag")
public func verbic_input_synthetic_tag() -> Int64 { inputSyntheticTag }

/// Returns 1 when this process may post keyboard events (granted with Accessibility), otherwise 0.
@_cdecl("verbic_input_post_event_access")
public func verbic_input_post_event_access() -> Int32 {
    CGPreflightPostEventAccess() ? 1 : 0
}

/// Posts Command down, V down, V up, Command up at the HID tap, tagged with the synthetic tag.
/// Returns 1 when posted, 0 when the events could not be created, -1 without post-event access
/// (the system would drop them silently). Posting does not prove the target accepted the paste.
@_cdecl("verbic_input_send_paste")
public func verbic_input_send_paste() -> Int32 {
    guard CGPreflightPostEventAccess() else { return -1 }
    guard let source = CGEventSource(stateID: .combinedSessionState) else { return 0 }
    source.userData = inputSyntheticTag
    // Do not hold back the user's own keystrokes after the paste.
    source.localEventsSuppressionInterval = 0
    let steps: [(CGKeyCode, Bool, CGEventFlags)] = [
        (commandKeyCode, true, .maskCommand), (vKeyCode, true, .maskCommand),
        (vKeyCode, false, .maskCommand), (commandKeyCode, false, []),
    ]
    var events: [CGEvent] = []
    for (key, down, flags) in steps {
        guard let event = CGEvent(keyboardEventSource: source, virtualKey: key, keyDown: down) else { return 0 }
        event.flags = flags
        event.setIntegerValueField(.eventSourceUserData, value: inputSyntheticTag)
        events.append(event)
    }
    for event in events { event.post(tap: .cghidEventTap) }
    return 1
}

/// Returns 1 when the hardware key code is held in the combined session state, 0 when not,
/// -1 for a code outside 0...0xFFFF.
@_cdecl("verbic_input_key_is_down")
public func verbic_input_key_is_down(_ keyCode: Int32) -> Int32 {
    guard (0...0xFFFF).contains(keyCode) else { return -1 }
    return CGEventSource.keyState(.combinedSessionState, key: CGKeyCode(keyCode)) ? 1 : 0
}
