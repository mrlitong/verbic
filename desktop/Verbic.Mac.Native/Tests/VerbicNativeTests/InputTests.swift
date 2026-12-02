import AppKit
import XCTest
@testable import VerbicNative

// Pasteboard tests use a private named pasteboard per test and never touch the general
// pasteboard. Nothing here posts events or inspects other applications.
final class InputTests: XCTestCase {
    private var boardName = ""
    private var board: NSPasteboard { NSPasteboard(name: NSPasteboard.Name(boardName)) }

    override func setUp() {
        boardName = "com.verbic.native-tests.\(UUID().uuidString)"
    }

    override func tearDown() {
        _ = verbic_input_pasteboard_release(boardName)
    }

    private func facts(_ role: String?, subrole: String? = nil, enabled: Bool? = nil, focused: Bool? = nil,
                       settable: Bool = false, ancestor: Bool = false) -> FocusFlags {
        classifyFocus(FocusFacts(role: role, subrole: subrole, enabled: enabled, focused: focused,
                                 valueSettable: settable, editableAncestor: ancestor))
    }

    func testLoginWindowAndLockedSessionHaveNoPasteTarget() {
        let unlocked = [kCGSessionLoginDoneKey: true]
        XCTAssertTrue(acceptsPasteTarget(bundleId: "com.apple.TextEdit", session: unlocked))
        XCTAssertFalse(acceptsPasteTarget(bundleId: "com.apple.loginwindow", session: unlocked))
        XCTAssertFalse(acceptsPasteTarget(bundleId: "com.apple.TextEdit",
            session: [kCGSessionLoginDoneKey: true, "CGSSessionScreenIsLocked": true]))
        XCTAssertFalse(acceptsPasteTarget(bundleId: nil, session: [kCGSessionLoginDoneKey: false]))
        XCTAssertFalse(acceptsPasteTarget(bundleId: nil, session: nil))
    }

    func testPasswordAndDisabledElementsBlockDelivery() {
        XCTAssertTrue(facts("AXTextField", subrole: "AXSecureTextField", settable: true).contains([.blocked, .secure]))
        XCTAssertTrue(facts("AXSecureTextField").contains(.blocked))
        XCTAssertFalse(facts("AXTextField", subrole: "AXSecureTextField", settable: true).contains(.editable))
        XCTAssertTrue(facts("AXTextField", enabled: false, settable: true).contains(.blocked))
        XCTAssertFalse(facts("AXTextField", enabled: false, settable: true).contains(.enabled))
    }

    func testTextRolesWithSettableValueAreEditable() {
        for role in ["AXTextField", "AXTextArea", "AXComboBox"] {
            let flags = facts(role, settable: true)
            XCTAssertTrue(flags.contains(.editable), role)
            XCTAssertFalse(flags.contains(.blocked), role)
        }
        XCTAssertTrue(facts("AXTextField", subrole: "AXSearchField", enabled: true, focused: true, settable: true).contains(.editable))
    }

    func testReadOnlyUnfocusedAndNonTextElementsAreUnknown() {
        XCTAssertFalse(facts("AXTextArea").contains(.editable), "read-only text view")
        XCTAssertFalse(facts("AXTextField", focused: false, settable: true).contains(.editable), "no keyboard focus")
        // Writable but not an editor: renamable items, table cells, sliders.
        for role in ["AXCell", "AXRow", "AXImage", "AXSlider", "AXStaticText", "AXWebArea", "AXButton"] {
            let flags = facts(role, settable: true)
            XCTAssertFalse(flags.contains(.editable), role)
            XCTAssertFalse(flags.contains(.blocked), role)
        }
        XCTAssertFalse(facts(nil).contains(.editable))
    }

    func testEditableWebRegionsAreEditable() {
        XCTAssertTrue(facts("AXGroup", ancestor: true).contains(.editable))
        XCTAssertFalse(facts("AXGroup", focused: false, ancestor: true).contains(.editable))
    }

    func testClassifyExportMatchesSwiftRules() {
        let flags = FocusFlags(rawValue: verbic_input_classify_focus("AXTextField", "AXSecureTextField", -1, -1, 1, 0))
        XCTAssertTrue(flags.contains([.element, .blocked, .secure, .enabled, .focused, .valueSettable]))
        XCTAssertEqual(FocusFlags(rawValue: verbic_input_classify_focus("AXTextArea", nil, 1, 1, 1, 0)).contains(.editable), true)
    }

    func testChromiumClassification() {
        for id in ["com.google.Chrome", "com.google.Chrome.canary", "com.microsoft.edgemac", "com.microsoft.edgemac.Dev",
                   "company.thebrowser.Browser", "com.brave.Browser", "com.microsoft.VSCode",
                   "com.todesktop.230313mzl4w4u92", "com.electron.lark", "org.chromium.Chromium"] {
            XCTAssertTrue(isChromiumLike(bundleId: id, evidence: []), id)
        }
        for id in ["com.apple.Safari", "com.apple.Terminal", "com.googlecode.iterm2", "com.tencent.xinWeChat",
                   "com.google.Chromecast", "com.microsoft.VSCodeInsidersX", ""] {
            XCTAssertFalse(isChromiumLike(bundleId: id, evidence: []), id)
        }
        XCTAssertFalse(isChromiumLike(bundleId: nil, evidence: []))
        XCTAssertTrue(isChromiumLike(bundleId: "com.example.unknown", evidence: ["Electron Framework.framework"]))
    }

    func testChromiumEvidenceFromBundleLayout() throws {
        let root = FileManager.default.temporaryDirectory.appendingPathComponent("verbic-input-tests-\(UUID().uuidString)")
        defer { try? FileManager.default.removeItem(at: root) }
        let frameworks = root.appendingPathComponent("Sample.app/Contents/Frameworks")
        let files = FileManager.default
        try files.createDirectory(at: frameworks.appendingPathComponent("Electron Framework.framework"), withIntermediateDirectories: true)
        let product = frameworks.appendingPathComponent("Sample Framework.framework/Resources")
        try files.createDirectory(at: product, withIntermediateDirectories: true)
        try Data().write(to: product.appendingPathComponent("chrome_100_percent.pak"))
        try files.createDirectory(at: frameworks.appendingPathComponent("Sparkle.framework/Resources"), withIntermediateDirectories: true)
        XCTAssertEqual(chromiumEvidence(frameworksDirectory: frameworks), ["Electron Framework.framework", "Sample Framework.framework"])

        try files.removeItem(at: frameworks.appendingPathComponent("Electron Framework.framework"))
        try files.removeItem(at: frameworks.appendingPathComponent("Sample Framework.framework"))
        XCTAssertEqual(chromiumEvidence(frameworksDirectory: frameworks), [])
        let bundle = root.appendingPathComponent("Sample.app").path
        XCTAssertEqual(verbic_input_is_chromium_like("com.example.native", bundle), 0)
        XCTAssertEqual(verbic_input_is_chromium_like("com.google.Chrome", nil), 1)
        XCTAssertEqual(chromiumEvidence(frameworksDirectory: root.appendingPathComponent("missing")), [])
    }

    func testWriteTextOwnsChangeCountAndMarksTransient() {
        var count = -1
        XCTAssertEqual(verbic_input_pasteboard_write_text(boardName, "琢言 🎙", &count), 0)
        XCTAssertEqual(count, board.changeCount)
        XCTAssertEqual(verbic_input_pasteboard_change_count(boardName), count)
        XCTAssertEqual(board.string(forType: .string), "琢言 🎙")
        XCTAssertTrue(board.types?.contains(transientPasteboardType) == true)
        let text = verbic_input_pasteboard_read_text(boardName)
        XCTAssertEqual(text.map { String(cString: $0) }, "琢言 🎙")
        verbic_free(text)
        XCTAssertEqual(verbic_input_pasteboard_write_text(boardName, nil, &count), -1)
    }

    func testSnapshotRestoresEveryItemAndType() throws {
        board.clearContents()
        let first = NSPasteboardItem()
        first.setString("original", forType: .string)
        first.setString("<b>original</b>", forType: .html)
        let second = NSPasteboardItem()
        second.setData(Data([0, 1, 2, 255]), forType: NSPasteboard.PasteboardType("com.verbic.test.binary"))
        XCTAssertTrue(board.writeObjects([first, second]))

        let snapshot = try XCTUnwrap(verbic_input_pasteboard_snapshot(boardName))
        defer { verbic_input_pasteboard_snapshot_free(snapshot) }
        XCTAssertEqual(verbic_input_pasteboard_snapshot_items(snapshot), 2)
        var inserted = -1
        XCTAssertEqual(verbic_input_pasteboard_write_text(boardName, "transcript", &inserted), 0)
        let replaced = try XCTUnwrap(verbic_input_pasteboard_snapshot(boardName))
        XCTAssertEqual(verbic_input_pasteboard_snapshot_equal(snapshot, replaced), 0)
        verbic_input_pasteboard_snapshot_free(replaced)

        let restored = verbic_input_pasteboard_restore(boardName, snapshot)
        XCTAssertGreaterThan(restored, inserted)
        XCTAssertEqual(restored, board.changeCount)
        let items = try XCTUnwrap(board.pasteboardItems)
        XCTAssertEqual(items.count, 2)
        XCTAssertEqual(items[0].string(forType: .string), "original")
        XCTAssertEqual(items[0].string(forType: .html), "<b>original</b>")
        XCTAssertEqual(items[1].data(forType: NSPasteboard.PasteboardType("com.verbic.test.binary")), Data([0, 1, 2, 255]))
        let again = try XCTUnwrap(verbic_input_pasteboard_snapshot(boardName))
        XCTAssertEqual(verbic_input_pasteboard_snapshot_equal(snapshot, again), 1)
        verbic_input_pasteboard_snapshot_free(again)
    }

    func testEmptyPasteboardSnapshotRestoresEmpty() throws {
        board.clearContents()
        let snapshot = try XCTUnwrap(verbic_input_pasteboard_snapshot(boardName))
        defer { verbic_input_pasteboard_snapshot_free(snapshot) }
        XCTAssertEqual(verbic_input_pasteboard_snapshot_items(snapshot), 0)
        var count = -1
        _ = verbic_input_pasteboard_write_text(boardName, "transcript", &count)
        XCTAssertGreaterThanOrEqual(verbic_input_pasteboard_restore(boardName, snapshot), 0)
        XCTAssertEqual(board.pasteboardItems?.count ?? 0, 0)
    }

    func testUnreadableTypePreservesReadableFormats() throws {
        let partial = PasteboardSnapshot(items: [[(.string, Data("a".utf8))]])
        XCTAssertFalse(partial.matches(PasteboardSnapshot(items: [])))
        // A promised type whose provider never supplies data cannot be materialized.
        board.clearContents()
        let item = NSPasteboardItem()
        item.setString("visible", forType: .string)
        let provider = SilentProvider()
        XCTAssertTrue(item.setDataProvider(provider, forTypes: [NSPasteboard.PasteboardType("com.verbic.test.promised")]))
        XCTAssertTrue(board.writeObjects([item]))
        let snapshot = try XCTUnwrap(verbic_input_pasteboard_snapshot(boardName))
        defer { verbic_input_pasteboard_snapshot_free(snapshot) }
        XCTAssertEqual(verbic_input_pasteboard_snapshot_complete(snapshot), 0)
        var count = -1
        _ = verbic_input_pasteboard_write_text(boardName, "transcript", &count)
        XCTAssertGreaterThanOrEqual(verbic_input_pasteboard_restore(boardName, snapshot), 0)
        XCTAssertEqual(board.string(forType: .string), "visible")
        withExtendedLifetime(provider) {}
    }

    func testOnlyUnreadableFormatsRestoreEmpty() throws {
        board.clearContents()
        let item = NSPasteboardItem()
        let provider = SilentProvider()
        XCTAssertTrue(item.setDataProvider(provider, forTypes: [NSPasteboard.PasteboardType("com.verbic.test.promised")]))
        XCTAssertTrue(board.writeObjects([item]))
        let snapshot = try XCTUnwrap(verbic_input_pasteboard_snapshot(boardName))
        defer { verbic_input_pasteboard_snapshot_free(snapshot) }
        XCTAssertEqual(verbic_input_pasteboard_snapshot_complete(snapshot), 0)
        XCTAssertEqual(verbic_input_pasteboard_snapshot_items(snapshot), 0)
        var count = -1
        _ = verbic_input_pasteboard_write_text(boardName, "transcript", &count)
        XCTAssertGreaterThanOrEqual(verbic_input_pasteboard_restore(boardName, snapshot), 0)
        XCTAssertEqual(board.pasteboardItems?.count ?? 0, 0)
        withExtendedLifetime(provider) {}
    }

    func testNullArgumentsAndGeneralPasteboardRefusals() {
        XCTAssertEqual(verbic_input_pasteboard_snapshot_items(nil), -1)
        XCTAssertEqual(verbic_input_pasteboard_snapshot_equal(nil, nil), 0)
        XCTAssertEqual(verbic_input_pasteboard_restore(boardName, nil), -1)
        verbic_input_pasteboard_snapshot_free(nil)
        // Test helpers never read or release the user's clipboard.
        XCTAssertNil(verbic_input_pasteboard_read_text(nil))
        XCTAssertNil(verbic_input_pasteboard_read_text(""))
        XCTAssertNil(verbic_input_pasteboard_read_text(NSPasteboard.Name.general.rawValue))
        XCTAssertEqual(verbic_input_pasteboard_release(nil), -1)
        XCTAssertEqual(verbic_input_pasteboard_release(NSPasteboard.Name.general.rawValue), -1)
    }

    func testKeyStateAndTag() {
        XCTAssertEqual(verbic_input_synthetic_tag(), 0x4B50534B)
        XCTAssertEqual(verbic_input_key_is_down(-1), -1)
        XCTAssertEqual(verbic_input_key_is_down(0x10000), -1)
        XCTAssertTrue([0, 1].contains(verbic_input_key_is_down(0x09)))
        XCTAssertTrue([0, 1].contains(verbic_input_post_event_access()))
    }

    func testFrontmostAndFocusArgumentChecks() {
        XCTAssertEqual(verbic_input_frontmost(nil, nil, nil), -1)
        var pid: Int32 = -1
        var bundle: UnsafeMutablePointer<CChar>?
        var appName: UnsafeMutablePointer<CChar>?
        XCTAssertTrue([0, 1, 2].contains(verbic_input_frontmost(&pid, &bundle, &appName)))
        verbic_free(bundle)
        verbic_free(appName)
        XCTAssertGreaterThanOrEqual(pid, 0)

        var flags: Int32 = -1
        XCTAssertEqual(verbic_input_focus(0, 0, &flags, nil, nil), AXError.illegalArgument.rawValue)
        XCTAssertEqual(flags, 0)
        XCTAssertEqual(verbic_input_focus(getpid(), 0, nil, nil, nil), AXError.illegalArgument.rawValue)
    }
}

private final class SilentProvider: NSObject, NSPasteboardItemDataProvider {
    func pasteboard(_ pasteboard: NSPasteboard?, item: NSPasteboardItem, provideDataForType type: NSPasteboard.PasteboardType) {}
}
