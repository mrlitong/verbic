using System.Runtime.InteropServices;
using System.Text;

namespace Verbic;

// Windows Credential Manager encrypts the key for this Windows user.
internal sealed class KeyStore : IKeyStore
{
    public static KeyStore Instance { get; } = new();
    KeyStore() { }
    string? IKeyStore.Load(bool throwOnError) => Load(throwOnError);
    void IKeyStore.Save(string? key) => Save(key);
    const string Target = "Verbic/DashScope";
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct Credential
    {
        public uint Flags, Type;
        public string TargetName, Comment;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWritten;
        public uint CredentialBlobSize;
        public IntPtr CredentialBlob;
        public uint Persist, AttributeCount;
        public IntPtr Attributes;
        public string? TargetAlias, UserName;
    }
    [DllImport("advapi32.dll", EntryPoint = "CredWriteW", CharSet = CharSet.Unicode, SetLastError = true)] static extern bool Write(ref Credential credential, uint flags);
    [DllImport("advapi32.dll", EntryPoint = "CredReadW", CharSet = CharSet.Unicode, SetLastError = true)] static extern bool Read(string target, uint type, uint flags, out IntPtr credential);
    [DllImport("advapi32.dll", EntryPoint = "CredDeleteW", CharSet = CharSet.Unicode, SetLastError = true)] static extern bool Delete(string target, uint type, uint flags);
    [DllImport("advapi32.dll")] static extern void CredFree(IntPtr credential);
    public static void Save(string? key)
    {
        // A missing previous key must be restored by deleting the new credential.
        if (key is null)
        {
            if (!Delete(Target, 1, 0))
            {
                int error = Marshal.GetLastWin32Error();
                if (error != 1168) throw new System.ComponentModel.Win32Exception(error); // ERROR_NOT_FOUND
            }
            return;
        }
        byte[] bytes = Encoding.Unicode.GetBytes(key.Trim());
        IntPtr ptr = Marshal.AllocHGlobal(bytes.Length);
        try
        {
            Marshal.Copy(bytes, 0, ptr, bytes.Length);
            var credential = new Credential { Type = 1, TargetName = Target, Comment = L10n.Get("Settings.CredentialDescription"), CredentialBlobSize = (uint)bytes.Length, CredentialBlob = ptr, Persist = 2, UserName = Environment.UserName };
            if (!Write(ref credential, 0)) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        }
        finally { for (int i = 0; i < bytes.Length; i++) Marshal.WriteByte(ptr, i, 0); Marshal.FreeHGlobal(ptr); Array.Clear(bytes); }
    }
    public static string? Load(bool throwOnError = false)
    {
        var current = ReadKey(Target, throwOnError);
        if (current is not null) return current;
        var previous = ReadKey("Koupen/DashScope", throwOnError);
        if (previous is not null) Save(previous);
        return previous;
    }
    static string? ReadKey(string target, bool throwOnError)
    {
        if (!Read(target, 1, 0, out var pointer))
        {
            int error = Marshal.GetLastWin32Error();
            if (error == 1168 || !throwOnError) return null; // ERROR_NOT_FOUND
            // A failed rollback snapshot must not be mistaken for an absent key.
            throw new System.ComponentModel.Win32Exception(error);
        }
        try { var c = Marshal.PtrToStructure<Credential>(pointer); return Marshal.PtrToStringUni(c.CredentialBlob, (int)c.CredentialBlobSize / 2); }
        finally { CredFree(pointer); }
    }
}
