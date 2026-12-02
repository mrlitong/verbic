import XCTest
@testable import VerbicNative

// Only read-only queries run here; request functions would show system prompts.
final class PermissionsTests: XCTestCase {
    func testStatusQueriesReturnKnownValues() {
        XCTAssertTrue([0, 1].contains(verbic_permissions_accessibility_status()))
        XCTAssertTrue([0, 1].contains(verbic_permissions_input_monitoring_status()))
        XCTAssertTrue((0...3).contains(verbic_permissions_microphone_status()))
    }

    func testSettingsPanesAreKnownURLs() {
        XCTAssertEqual(permissionSettingsURLs.count, 3)
        for value in permissionSettingsURLs { XCTAssertNotNil(URL(string: value)) }
        XCTAssertTrue(permissionSettingsURLs[0].hasSuffix("Privacy_Accessibility"))
        XCTAssertTrue(permissionSettingsURLs[1].hasSuffix("Privacy_ListenEvent"))
        XCTAssertTrue(permissionSettingsURLs[2].hasSuffix("Privacy_Microphone"))
    }

    func testUnknownPaneIsRejectedWithoutOpening() {
        XCTAssertEqual(verbic_permissions_open_settings(-1), -1)
        XCTAssertEqual(verbic_permissions_open_settings(3), -1)
    }
}
