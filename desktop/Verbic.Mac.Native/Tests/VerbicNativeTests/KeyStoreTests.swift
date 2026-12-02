import XCTest
@testable import VerbicNative

// Every test uses its own service name and never touches the real Verbic/DashScope item.
final class KeyStoreTests: XCTestCase {
    private var service = ""
    private let account = NSUserName()

    override func setUp() {
        service = "Verbic/NativeTests/\(UUID().uuidString)"
    }

    override func tearDown() {
        _ = verbic_keystore_delete(service, account)
    }

    private func load(allowUI: Int32 = 0) -> (Int32, String?) {
        var pointer: UnsafeMutablePointer<CChar>?
        let status = verbic_keystore_load(service, account, allowUI, &pointer)
        defer { verbic_free(pointer) }
        return (status, pointer.map { String(cString: $0) })
    }

    private func save(_ value: String) -> Int32 {
        let bytes = Array(value.utf8)
        return bytes.withUnsafeBufferPointer { verbic_keystore_save(service, account, $0.baseAddress, $0.count, "Verbic native tests") }
    }

    func testMissingItemReportsNotFound() {
        let (status, value) = load()
        XCTAssertEqual(status, errSecItemNotFound)
        XCTAssertNil(value)
        XCTAssertEqual(verbic_keystore_delete(service, account), errSecItemNotFound)
    }

    func testSaveLoadReplaceDelete() {
        XCTAssertEqual(save("first-key"), errSecSuccess)
        XCTAssertEqual(load().1, "first-key")
        XCTAssertEqual(save("第二个-key-🔑"), errSecSuccess)
        let (status, value) = load()
        XCTAssertEqual(status, errSecSuccess)
        XCTAssertEqual(value, "第二个-key-🔑")
        XCTAssertEqual(verbic_keystore_delete(service, account), errSecSuccess)
        XCTAssertEqual(load().0, errSecItemNotFound)
    }

    func testInvalidArgumentsReturnParamError() {
        var pointer: UnsafeMutablePointer<CChar>?
        XCTAssertEqual(verbic_keystore_load(nil, account, 0, &pointer), errSecParam)
        XCTAssertNil(pointer)
        XCTAssertEqual(verbic_keystore_save(service, account, nil, 4, nil), errSecParam)
        XCTAssertEqual(verbic_keystore_delete(service, nil), errSecParam)
    }

    func testBackgroundReadsNeverShowKeychainUI() {
        let silent = keychainLoadQuery(service, account, allowUI: false)
        XCTAssertEqual(silent[kSecUseAuthenticationUI as String] as? String, kSecUseAuthenticationUISkip as String)
        XCTAssertEqual(silent[kSecAttrService as String] as? String, service)
        XCTAssertEqual(silent[kSecReturnData as String] as? Bool, true)
        let interactive = keychainLoadQuery(service, account, allowUI: true)
        XCTAssertNil(interactive[kSecUseAuthenticationUI as String])
        XCTAssertEqual(interactive[kSecAttrAccount as String] as? String, account)
    }

    func testSilentAndInteractiveReadsReturnTheSameItem() {
        XCTAssertEqual(save("shared-key"), errSecSuccess)
        let silent = load(allowUI: 0), interactive = load(allowUI: 1)
        XCTAssertEqual(silent.0, errSecSuccess)
        XCTAssertEqual(silent.1, "shared-key")
        XCTAssertEqual(interactive.0, errSecSuccess)
        XCTAssertEqual(interactive.1, "shared-key")
    }

    func testStatusDescription() throws {
        let pointer = try XCTUnwrap(verbic_keystore_describe(errSecItemNotFound))
        XCTAssertFalse(String(cString: pointer).isEmpty)
        verbic_free(pointer)
    }
}
