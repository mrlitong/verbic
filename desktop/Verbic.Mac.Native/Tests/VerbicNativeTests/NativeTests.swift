import XCTest
@testable import VerbicNative

final class NativeTests: XCTestCase {
    func testVersionIsReturnedAsOwnedString() throws {
        let pointer = try XCTUnwrap(verbic_native_version())
        XCTAssertEqual(String(cString: pointer), verbicNativeVersion)
        verbic_free(pointer)
    }

    func testFreeAcceptsNull() {
        verbic_free(nil)
    }
}
