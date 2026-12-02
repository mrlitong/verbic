using System.IO;
using System.Security;
using Microsoft.Win32;

namespace Verbic;

// Only our own HKCU values. No registration from startup, installers or tests.
internal static class WindowsLoginStartup
{
    const string RunPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    const string ApprovalPath = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
    const string Name = "Verbic";
    static string Command => $"\"{Environment.ProcessPath}\" --tray";

    // Migrate only the previous Verbic command. Keep Task Manager's approval bytes untouched.
    public static void MigrateInstalledPath()
    {
        try
        {
            using var run = Registry.CurrentUser.OpenSubKey(RunPath, writable: true);
            if (run?.GetValue(Name) is not string old || string.Equals(old, Command, StringComparison.OrdinalIgnoreCase)
                || !old.StartsWith('"') || !old.EndsWith("\" --tray", StringComparison.OrdinalIgnoreCase)) return;
            string path = old[1..^8];
            if (!Path.IsPathFullyQualified(path) || !string.Equals(Path.GetFileName(path), "Verbic.exe", StringComparison.OrdinalIgnoreCase)
                || !File.Exists(path)) return;
            var identity = System.Diagnostics.FileVersionInfo.GetVersionInfo(path);
            if (identity.ProductName is { Length: > 0 } name && name == System.Diagnostics.FileVersionInfo.GetVersionInfo(Environment.ProcessPath!).ProductName) run.SetValue(Name, Command, RegistryValueKind.String);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or SecurityException or ArgumentException) { }
    }

    public static bool IsEnabled()
    {
        try
        {
            using var run = Registry.CurrentUser.OpenSubKey(RunPath);
            if (!string.Equals(run?.GetValue(Name) as string, Command, StringComparison.OrdinalIgnoreCase)) return false;
            using var approval = Registry.CurrentUser.OpenSubKey(ApprovalPath);
            var value = approval?.GetValue(Name);
            return value is null || value is byte[] bytes && bytes.Length >= 4 && BitConverter.ToUInt32(bytes, 0) is 0 or 2;
        }
        // Denied or unavailable registry reads display Off, as the product contract specifies.
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or SecurityException) { return false; }
    }

    public static bool Change(bool enabled)
    {
        try
        {
            if (enabled)
            {
                using var run = Registry.CurrentUser.CreateSubKey(RunPath);
                run.SetValue(Name, Command, RegistryValueKind.String);
            }
            else
            {
                using var run = Registry.CurrentUser.OpenSubKey(RunPath, writable: true);
                run?.DeleteValue(Name, throwOnMissingValue: false);
            }
            // Explicitly enabling in Verbic overrides Task Manager's previous disable choice.
            using var approval = Registry.CurrentUser.OpenSubKey(ApprovalPath, writable: true);
            approval?.DeleteValue(Name, throwOnMissingValue: false);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or SecurityException) { return false; }
    }
}
