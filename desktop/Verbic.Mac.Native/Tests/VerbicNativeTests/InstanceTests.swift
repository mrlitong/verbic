import XCTest
@testable import VerbicNative

private final class Signals: @unchecked Sendable {
    let lock = NSLock()
    var values: [Int32] = []
    var mainThread: [Bool] = []
    let expectation: XCTestExpectation
    init(_ expectation: XCTestExpectation) { self.expectation = expectation }
}

private let recordSignal: AppearanceCallback = { context, value in
    let signals = Unmanaged<Signals>.fromOpaque(context!).takeUnretainedValue()
    signals.lock.lock()
    signals.values.append(value)
    signals.mainThread.append(Thread.isMainThread)
    signals.lock.unlock()
    signals.expectation.fulfill()
}

private let ignoreSignal: AppearanceCallback = { _, _ in }

// Uses a private notification name: posting com.verbic.mac.show would bring up the window of
// a Verbic running on this machine.
final class InstanceTests: XCTestCase {
    func testShowRequestReachesMainThreadWithZeroValue() {
        let name = "com.verbic.native-tests.show.\(UUID().uuidString)"
        let signals = Signals(expectation(description: "show request delivered"))
        let context = Unmanaged.passRetained(signals).toOpaque()
        defer { Unmanaged<Signals>.fromOpaque(context).release() }

        let token = DistributedObservers.shared.observe(name: name, callback: recordSignal, context: context, value: { 0 })
        XCTAssertGreaterThan(token, 0)
        postShowMain(name: name)
        wait(for: [signals.expectation], timeout: 5)
        XCTAssertTrue(DistributedObservers.shared.unobserve(token))
        signals.lock.lock(); defer { signals.lock.unlock() }
        XCTAssertEqual(signals.values, [0])
        XCTAssertEqual(signals.mainThread, [true])
    }

    func testExportedShowObserverRegistersAndRemoves() {
        XCTAssertEqual(showMainNotification, "com.verbic.mac.show")
        XCTAssertEqual(verbic_instance_observe_show(nil, nil), 0)
        let token = verbic_instance_observe_show(ignoreSignal, nil)
        XCTAssertGreaterThan(token, 0)
        XCTAssertEqual(verbic_instance_unobserve(token), 0)
        XCTAssertEqual(verbic_instance_unobserve(token), -1)
    }
}
