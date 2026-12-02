using System.Runtime.InteropServices;

namespace Verbic;

internal enum MacPermission { Accessibility = 0, InputMonitoring = 1, Microphone = 2 }

// Mirrors AVAuthorizationStatus.
internal enum MicrophoneAuthorization { NotDetermined = 0, Restricted = 1, Denied = 2, Authorized = 3 }

// Properties only query and never prompt. Request methods may show system prompts and are
// reserved for explicit user actions. Grants belong to the responsible process: an app
// started with `open`, or the terminal when run from a shell.
internal static unsafe partial class MacPermissions
{
    public static bool AccessibilityGranted => verbic_permissions_accessibility_status() != 0;
    public static bool InputMonitoringGranted => verbic_permissions_input_monitoring_status() != 0;
    public static MicrophoneAuthorization Microphone => (MicrophoneAuthorization)verbic_permissions_microphone_status();

    public static bool IsGranted(MacPermission permission) => permission switch
    {
        MacPermission.Accessibility => AccessibilityGranted,
        MacPermission.InputMonitoring => InputMonitoringGranted,
        MacPermission.Microphone => Microphone == MicrophoneAuthorization.Authorized,
        _ => throw new ArgumentOutOfRangeException(nameof(permission)),
    };

    // Shows the Accessibility prompt when not yet trusted; returns the current trust.
    public static bool RequestAccessibility() => verbic_permissions_accessibility_request() != 0;

    // Shows the Input Monitoring prompt on first use; returns whether access is granted now.
    public static bool RequestInputMonitoring() => verbic_permissions_input_monitoring_request() != 0;

    // Completes on a background thread once the user answers (immediately when already decided).
    public static Task<bool> RequestMicrophoneAsync()
    {
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var handle = GCHandle.Alloc(completion);
        verbic_permissions_microphone_request(&OnMicrophoneAnswered, GCHandle.ToIntPtr(handle));
        return completion.Task;
    }

    public static bool OpenSettings(MacPermission pane) => verbic_permissions_open_settings((int)pane) == 0;

    [UnmanagedCallersOnly]
    static void OnMicrophoneAnswered(nint context, int granted)
    {
        var handle = GCHandle.FromIntPtr(context);
        var completion = (TaskCompletionSource<bool>)handle.Target!;
        handle.Free();
        completion.TrySetResult(granted != 0);
    }

    [LibraryImport(MacNative.Library)] private static partial int verbic_permissions_accessibility_status();
    [LibraryImport(MacNative.Library)] private static partial int verbic_permissions_accessibility_request();
    [LibraryImport(MacNative.Library)] private static partial int verbic_permissions_input_monitoring_status();
    [LibraryImport(MacNative.Library)] private static partial int verbic_permissions_input_monitoring_request();
    [LibraryImport(MacNative.Library)] private static partial int verbic_permissions_microphone_status();
    [LibraryImport(MacNative.Library)] private static partial void verbic_permissions_microphone_request(delegate* unmanaged<nint, int, void> callback, nint context);
    [LibraryImport(MacNative.Library)] private static partial int verbic_permissions_open_settings(int pane);
}
