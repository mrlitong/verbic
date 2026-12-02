namespace Verbic;

// Sent means OS paste/key dispatch only. It never proves target acceptance.
internal readonly record struct InputDelivery(bool Sent, bool ShowResult, string Reason, InputReason Code = InputReason.None,
    AccessibilityStatus Accessibility = AccessibilityStatus.NotInspected, string? Application = null,
    ClipboardRestoreStatus ClipboardRestore = ClipboardRestoreStatus.NotNeeded, int? NativeStatus = null, int? ControlType = null, int? FocusFlags = null, bool? KeyboardFocus = null,
    Task<ClipboardRestoreStatus>? Restoration = null, bool ClipboardWaitExpired = false);
