import Foundation

// C ABI conventions shared by every module:
// - Exports are named verbic_<module>_<action> and never let Swift errors cross the boundary;
//   failures are reported as return codes or OSStatus values.
// - Returned strings are NUL-terminated UTF-8 allocated with malloc; the caller releases
//   them with verbic_free.
// - Callbacks are C function pointers with an opaque context pointer owned by the caller.

let verbicNativeVersion = "0.1.0"

func makeCString(_ value: String) -> UnsafeMutablePointer<CChar>? {
    strdup(value)
}

func readCString(_ pointer: UnsafePointer<CChar>?) -> String? {
    pointer.map { String(cString: $0) }
}

@_cdecl("verbic_native_version")
public func verbic_native_version() -> UnsafeMutablePointer<CChar>? {
    makeCString(verbicNativeVersion)
}

@_cdecl("verbic_free")
public func verbic_free(_ pointer: UnsafeMutablePointer<CChar>?) {
    guard let pointer else { return }
    // Returned strings may hold credentials, so wipe them before releasing.
    let length = strlen(pointer)
    _ = memset_s(pointer, length, 0, length)
    free(pointer)
}

/// Runs the main run loop for the given seconds so console hosts receive main-thread
/// deliveries. Returns 0, or -1 when not called on the main thread.
@_cdecl("verbic_native_run_main_loop")
public func verbic_native_run_main_loop(_ seconds: Double) -> Int32 {
    guard Thread.isMainThread else { return -1 }
    _ = CFRunLoopRunInMode(.defaultMode, max(0, seconds), false)
    return 0
}
