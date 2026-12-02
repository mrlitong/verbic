using System.IO;

namespace Verbic;

// --import-key-file <env file>: the DASHSCOPE_API_KEY= line goes to the head's credential store, and
// the entry exits without starting the UI or taking the single-instance lock, so it also works while
// the app is running or the screen is locked (both heads, 负责人取舍第 6 条). On macOS the keychain item
// is created by the signed app, so the app's later silent reads succeed; an item added with the security
// tool would need user approval and read as missing. Messages never contain the key.
internal static class KeyImport
{
    const string Prefix = "DASHSCOPE_API_KEY=";

    internal static string? Parse(IEnumerable<string> lines)
    {
        string? line = lines.Select(l => l.Trim()).FirstOrDefault(l => l.StartsWith(Prefix, StringComparison.Ordinal));
        string? key = line?[Prefix.Length..].Trim();
        return string.IsNullOrEmpty(key) ? null : key;
    }

    // store names the head's credential store in the messages ("keychain", "Credential Manager");
    // storeFailed recognises its save failures (MacKeychainException, Win32Exception).
    public static int Run(string[] args, IKeyStore keys, string store, Func<Exception, bool> storeFailed, string? folder = null)
    {
        if (args.Length == 0)
        {
            Console.Error.WriteLine("--import-key-file requires a file with a DASHSCOPE_API_KEY=<key> line.");
            return 2;
        }
        string? key;
        try { key = Parse(File.ReadLines(args[0])); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine("Cannot read the key file: " + error.GetType().Name);
            return 1;
        }
        if (key is null)
        {
            Console.Error.WriteLine("The key file has no DASHSCOPE_API_KEY= line with a value.");
            return 2;
        }
        try { CredentialRevision.Save(folder ?? Settings.Folder, () => keys.Save(key)); }
        catch (Exception error) when (storeFailed(error) || error is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"Saving to the {store} failed: " + error.Message);
            return 1;
        }
        Console.WriteLine($"Imported the API key into the {store}.");
        return 0;
    }
}
