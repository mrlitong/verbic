using System.IO;

namespace Verbic;

// An opaque local generation, never derived from the key and never included in backups.
internal static class CredentialRevision
{
    static string PathAt(string folder) => Path.Combine(folder, "credential-revision.txt");
    internal static Guid? Read(string folder)
    {
        try
        {
            string path = PathAt(folder);
            if (!File.Exists(path))
            {
                Directory.CreateDirectory(folder);
                // Adopt an existing installation once. CreateNew cannot overwrite an import in progress.
                using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                using var output = new StreamWriter(stream);
                output.Write(Guid.NewGuid().ToString());
            }
            if (new FileInfo(path).Length > 64) return null;
            return Guid.TryParse(File.ReadAllText(path), out var value) ? value : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { LocalDiagnostics.Record(folder, DiagnosticEvent.FailureEvent(DiagnosticArea.Settings, error)); return null; }
    }
    internal static void Save(string folder, Action saveKey)
    {
        Directory.CreateDirectory(folder);
        File.WriteAllText(PathAt(folder), "unknown"); // If invalidation fails, leave the old key intact.
        saveKey();
        try { File.WriteAllText(PathAt(folder), Guid.NewGuid().ToString()); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { LocalDiagnostics.Record(folder, DiagnosticEvent.FailureEvent(DiagnosticArea.Settings, error)); }
    }
}
