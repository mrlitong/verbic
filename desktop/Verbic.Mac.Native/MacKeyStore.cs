using System.Runtime.InteropServices;
using System.Text;

namespace Verbic;

// Login keychain generic password, readable by this macOS user only. Reads never show a
// keychain prompt (timers, startup and recording read in the background); an item that would
// need one reads as absent. Explicit user actions (saving settings, testing the connection)
// go through Interactive, which lets the system ask.
internal sealed partial class MacKeyStore : IKeyStore
{
    const int ErrSecItemNotFound = -25300;
    public static MacKeyStore Instance { get; } = new("Verbic/DashScope", Environment.UserName);

    internal string Service { get; }
    internal string Account { get; }
    internal bool AllowUserInteraction { get; }

    // Tests pass an isolated service so the user's real credential is never touched.
    internal MacKeyStore(string service, string account, bool allowUserInteraction = false)
    {
        Service = service; Account = account; AllowUserInteraction = allowUserInteraction;
    }

    // The same item for a read the user asked for, which may show the system prompt.
    internal MacKeyStore Interactive => AllowUserInteraction ? this : new(Service, Account, allowUserInteraction: true);

    public string? Load(bool throwOnError = false)
    {
        int status = verbic_keystore_load(Service, Account, AllowUserInteraction ? 1 : 0, out nint value);
        return ReadResult(status, value, throwOnError);
    }

    // Same contract as the Windows KeyStore: absence is null; other failures are null unless
    // the caller needs to tell them apart, as the settings rollback snapshot does.
    internal static string? ReadResult(int status, nint value, bool throwOnError)
    {
        if (status == 0) return MacNative.TakeString(value);
        if (status == ErrSecItemNotFound || !throwOnError) return null;
        throw new MacKeychainException(status);
    }

    public unsafe void Save(string? key)
    {
        // A missing previous key must be restored by deleting the new item.
        if (key is null)
        {
            int deleted = verbic_keystore_delete(Service, Account);
            if (deleted != 0 && deleted != ErrSecItemNotFound) throw new MacKeychainException(deleted);
            return;
        }
        byte[] bytes = Encoding.UTF8.GetBytes(key.Trim());
        try
        {
            int status;
            fixed (byte* pointer = bytes)
                status = verbic_keystore_save(Service, Account, pointer, bytes.Length, L10n.Get("Settings.CredentialDescription"));
            if (status != 0) throw new MacKeychainException(status);
        }
        finally { Array.Clear(bytes); }
    }

    [LibraryImport(MacNative.Library, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int verbic_keystore_load(string service, string account, int allowUI, out nint value);
    [LibraryImport(MacNative.Library, StringMarshalling = StringMarshalling.Utf8)]
    private static unsafe partial int verbic_keystore_save(string service, string account, byte* bytes, nint length, string? comment);
    [LibraryImport(MacNative.Library, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int verbic_keystore_delete(string service, string account);
    [LibraryImport(MacNative.Library)]
    internal static partial nint verbic_keystore_describe(int status);
}

// The message is the system's own (localized) description, like Win32Exception on Windows.
internal sealed class MacKeychainException(int status)
    : Exception($"{MacNative.TakeString(MacKeyStore.verbic_keystore_describe(status)) ?? "Keychain error"} (OSStatus {status})")
{
    public int Status { get; } = status;
}
