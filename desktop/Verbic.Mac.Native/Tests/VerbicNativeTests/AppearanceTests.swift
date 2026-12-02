import XCTest
@testable import VerbicNative

private final class Received: @unchecked Sendable {
    let lock = NSLock()
    var values: [Int32] = []
    var threads: [String] = []
    let expectation: XCTestExpectation
    init(_ expectation: XCTestExpectation) { self.expectation = expectation }
}

private let recordAppearance: AppearanceCallback = { context, isDark in
    let received = Unmanaged<Received>.fromOpaque(context!).takeUnretainedValue()
    received.lock.lock()
    received.values.append(isDark)
    received.threads.append(Thread.isMainThread ? "main" : (Thread.current.name ?? "?"))
    received.lock.unlock()
    received.expectation.fulfill()
}

private let ignoreAppearance: AppearanceCallback = { _, _ in }

// Delivery is verified with a private notification name, so the test never changes the
// user's appearance setting. XCTest waits by running the main run loop, which is where the
// distributed center delivers.
final class AppearanceTests: XCTestCase {
    func testIsDarkReturnsBoolean() {
        XCTAssertTrue([0, 1].contains(verbic_appearance_is_dark()))
    }

    func testDistributedNotificationReachesMainThreadUntilRemoved() {
        let name = "com.verbic.native-tests.\(UUID().uuidString)"
        let received = Received(expectation(description: "notification delivered"))
        let context = Unmanaged.passRetained(received).toOpaque()
        defer { Unmanaged<Received>.fromOpaque(context).release() }

        let token = DistributedObservers.shared.observe(name: name, callback: recordAppearance, context: context)
        XCTAssertGreaterThan(token, 0)
        DistributedNotificationCenter.default().postNotificationName(.init(name), object: nil, userInfo: nil, deliverImmediately: true)
        wait(for: [received.expectation], timeout: 5)
        XCTAssertEqual(received.values, [verbic_appearance_is_dark()])
        XCTAssertEqual(received.threads, ["main"])

        XCTAssertTrue(DistributedObservers.shared.unobserve(token))
        XCTAssertFalse(DistributedObservers.shared.unobserve(token))
        DistributedNotificationCenter.default().postNotificationName(.init(name), object: nil, userInfo: nil, deliverImmediately: true)
        XCTAssertEqual(verbic_native_run_main_loop(0.5), 0)
        received.lock.lock(); defer { received.lock.unlock() }
        XCTAssertEqual(received.values.count, 1)
    }

    func testExportedObserveRequiresCallbackAndUnknownTokenFails() {
        XCTAssertEqual(verbic_appearance_observe(nil, nil), 0)
        XCTAssertEqual(verbic_appearance_unobserve(Int64.max), -1)
    }

    func testRunMainLoopRefusesBackgroundThreads() {
        let done = expectation(description: "background call")
        DispatchQueue.global().async {
            XCTAssertEqual(verbic_native_run_main_loop(0), -1)
            done.fulfill()
        }
        wait(for: [done], timeout: 5)
    }

    func testExportedObserveRegistersThemeNotification() {
        let token = verbic_appearance_observe(ignoreAppearance, nil)
        XCTAssertGreaterThan(token, 0)
        XCTAssertEqual(verbic_appearance_unobserve(token), 0)
    }
}
