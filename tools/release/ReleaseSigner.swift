import Foundation
import CryptoKit
import Security

// This command runs on the release Mac. Only public keys and signatures go to stdout.
let service = "com.verbic.release.ed25519"
let usage = "usage: release-signer init | public | sign FILE"
func fail(_ message: String) -> Never {
    FileHandle.standardError.write(Data((message + "\n").utf8))
    exit(1)
}
func check(_ status: OSStatus) {
    if status != errSecSuccess { fail("Keychain error \(status)") }
}
let args = Array(CommandLine.arguments.dropFirst())
guard args == ["init"] || args == ["public"] || (args.count == 2 && args[0] == "sign") else { fail(usage) }
var login: SecKeychain?
let path = NSHomeDirectory() + "/Library/Keychains/login.keychain-db"
check(SecKeychainOpen(path, &login))
let attributes: [String: Any] = [
    kSecClass as String: kSecClassGenericPassword, kSecAttrService as String: service,
    kSecAttrAccount as String: "stable", kSecAttrSynchronizable as String: false
]
var lookup = attributes
lookup[kSecMatchSearchList as String] = [login!]
lookup[kSecReturnData as String] = true
var item: CFTypeRef?
let status = SecItemCopyMatching(lookup as CFDictionary, &item)
let key: Curve25519.Signing.PrivateKey
if status == errSecItemNotFound && args == ["init"] {
    key = Curve25519.Signing.PrivateKey()
    var record = attributes
    record[kSecValueData as String] = key.rawRepresentation
    record[kSecUseKeychain as String] = login!
    check(SecItemAdd(record as CFDictionary, nil))
} else {
    check(status)
    guard let bytes = item as? Data else { fail("Missing signing key") }
    key = try Curve25519.Signing.PrivateKey(rawRepresentation: bytes)
}
if args[0] == "sign" {
    let bytes = try Data(contentsOf: URL(fileURLWithPath: args[1]), options: .mappedIfSafe)
    print(try key.signature(for: bytes).base64EncodedString())
} else {
    print(key.publicKey.rawRepresentation.base64EncodedString())
}
