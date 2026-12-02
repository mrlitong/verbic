import Foundation
import Security

// Generic password items in the login keychain. The service and account are parameters so
// tests can use isolated items instead of the real Verbic/DashScope credential.

func keychainQuery(_ service: String, _ account: String) -> [String: Any] {
    [kSecClass as String: kSecClassGenericPassword,
     kSecAttrService as String: service,
     kSecAttrAccount as String: account]
}

/// The read query. Without allowUI the system never shows a keychain prompt: an item that
/// would need one (for example after the app's signature changed) is skipped and reads as
/// errSecItemNotFound. Background reads use that; only explicit user actions allow the prompt.
func keychainLoadQuery(_ service: String, _ account: String, allowUI: Bool) -> [String: Any] {
    var query = keychainQuery(service, account)
    query[kSecReturnData as String] = true
    query[kSecMatchLimit as String] = kSecMatchLimitOne
    if !allowUI { query[kSecUseAuthenticationUI as String] = kSecUseAuthenticationUISkip }
    return query
}

/// Reads the secret into *value (release with verbic_free). allowUI is nonzero when the user
/// asked for the read and may answer a keychain prompt. Returns errSecSuccess,
/// errSecItemNotFound when absent (or skipped without UI), or another OSStatus.
@_cdecl("verbic_keystore_load")
public func verbic_keystore_load(
    _ service: UnsafePointer<CChar>?,
    _ account: UnsafePointer<CChar>?,
    _ allowUI: Int32,
    _ value: UnsafeMutablePointer<UnsafeMutablePointer<CChar>?>?
) -> Int32 {
    guard let service = readCString(service), let account = readCString(account), let value else { return errSecParam }
    value.pointee = nil
    let query = keychainLoadQuery(service, account, allowUI: allowUI != 0)
    var result: CFTypeRef?
    let status = SecItemCopyMatching(query as CFDictionary, &result)
    guard status == errSecSuccess else { return status }
    guard let result, CFGetTypeID(result) == CFDataGetTypeID() else { return errSecDecode }
    let data = result as! CFData
    let length = CFDataGetLength(data)
    guard let buffer = malloc(length + 1)?.assumingMemoryBound(to: CChar.self) else { return errSecAllocate }
    CFDataGetBytes(data, CFRange(location: 0, length: length), UnsafeMutableRawPointer(buffer).assumingMemoryBound(to: UInt8.self))
    buffer[length] = 0
    value.pointee = buffer
    return errSecSuccess
}

/// Creates or replaces the secret with `length` UTF-8 bytes. `comment` is optional.
@_cdecl("verbic_keystore_save")
public func verbic_keystore_save(
    _ service: UnsafePointer<CChar>?,
    _ account: UnsafePointer<CChar>?,
    _ bytes: UnsafePointer<UInt8>?,
    _ length: Int,
    _ comment: UnsafePointer<CChar>?
) -> Int32 {
    guard let service = readCString(service), let account = readCString(account), length >= 0,
          bytes != nil || length == 0 else { return errSecParam }
    let data = bytes.map { Data(bytes: $0, count: length) } ?? Data()
    var attributes: [String: Any] = [kSecValueData as String: data]
    if let comment = readCString(comment) { attributes[kSecAttrComment as String] = comment }
    let query = keychainQuery(service, account)
    let status = SecItemUpdate(query as CFDictionary, attributes as CFDictionary)
    guard status == errSecItemNotFound else { return status }
    return SecItemAdd(query.merging(attributes) { $1 } as CFDictionary, nil)
}

/// Deletes the item. Returns errSecSuccess, errSecItemNotFound when absent, or another OSStatus.
@_cdecl("verbic_keystore_delete")
public func verbic_keystore_delete(_ service: UnsafePointer<CChar>?, _ account: UnsafePointer<CChar>?) -> Int32 {
    guard let service = readCString(service), let account = readCString(account) else { return errSecParam }
    return SecItemDelete(keychainQuery(service, account) as CFDictionary)
}

/// Returns the system description of an OSStatus (release with verbic_free), or NULL.
@_cdecl("verbic_keystore_describe")
public func verbic_keystore_describe(_ status: Int32) -> UnsafeMutablePointer<CChar>? {
    guard let message = SecCopyErrorMessageString(status, nil) as String? else { return nil }
    return makeCString(message)
}
