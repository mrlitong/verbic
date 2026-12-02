using System.Runtime.InteropServices;

namespace Verbic;

internal readonly record struct InputTarget(long Identity, string? Application, bool Own, bool Closed = false);
internal readonly record struct InputFocus(bool Editable, bool Restricted, AccessibilityStatus Status, int? NativeStatus = null, int? ControlType = null, int? Flags = null, bool? KeyboardFocus = null);
internal readonly record struct ClipboardWrite(bool Success, long Sequence, bool Changed = false);
internal interface IInputClipboardSnapshot : IDisposable { bool Complete { get; } bool Restore(); }

// Native adapters supply platform clipboard, accessibility and paste effects; policy stays shared.
internal interface IInputDeliveryPort
{
    bool ShortcutHeld();
    InputTarget? Target();
    Task<InputFocus> InspectAsync(InputTarget target);
    bool SameTarget(InputTarget target);
    long ClipboardSequence { get; }
    IInputClipboardSnapshot? Snapshot();
    IInputClipboardSnapshot? Snapshot(Func<bool> keepReading) => Snapshot();
    ClipboardWrite Write(string text);
    InputDispatch Paste();
    Task CloseClipboardAsync() => Task.CompletedTask;
    Task<T> ClipboardAsync<T>(Func<T> action) => Task.FromResult(action());
    Task Delay(int milliseconds) => Task.Delay(milliseconds);
}

internal static class InputDeliveryFlow
{
    internal static async Task<InputDelivery> InsertAsync(IInputDeliveryPort port, string text, Func<bool> active,
        CancellationToken token = default, ClipboardDeliveryGate? clipboardGate = null, Action<DiagnosticEvent>? report = null)
    {
        var gate = clipboardGate ?? ClipboardDeliveryGate.Shared;
        string? application = null;
        var accessibility = AccessibilityStatus.NotInspected;
        InputFocus focus = default;
        InputDelivery Retain(InputReason code, string reason) => Details(new(false, true, reason, code, accessibility, application));
        InputDelivery Details(InputDelivery value) => value with { NativeStatus = focus.NativeStatus, ControlType = focus.ControlType, FocusFlags = focus.Flags, KeyboardFocus = focus.KeyboardFocus };
        void CheckActive() { token.ThrowIfCancellationRequested(); if (!active() || gate.Exiting) throw new OperationCanceledException(); }
        CheckActive();
        ClipboardBorrow? borrow = null;
        bool dispatched = false, slowTarget = false;
        var keys = new KeyReleaseWait(port.Delay);
        try
        {
            CheckActive();
            bool released = await keys.WaitAsync(port.ShortcutHeld, active, token);
            CheckActive();
            if (!released) return Retain(InputReason.ShortcutHeld, L10n.Get("DesktopInput.ShortcutHeld"));
            var target = port.Target();
            if (target is null) return Retain(InputReason.NoTarget, L10n.Get("DesktopInput.CopyToUse"));
            application = DiagnosticSafety.Identifier(target.Value.Application);
            if (target.Value.Own) return Retain(InputReason.OwnApplication, L10n.Get("DesktopInput.CopyToUse"));
            if (target.Value.Closed) return Retain(InputReason.TargetClosed, L10n.Get("DesktopInput.TargetClosed"));
            try { focus = await port.InspectAsync(target.Value).WaitAsync(TimeSpan.FromMilliseconds(800), token); }
            catch (TimeoutException) { focus = new(false, false, AccessibilityStatus.Timeout); }
            CheckActive();
            accessibility = focus.Status;
            if (focus.Restricted) return Retain(InputReason.RestrictedTarget, L10n.Get("DesktopInput.UnsupportedTarget"));
            if (!port.SameTarget(target.Value)) return Retain(InputReason.TargetChanged, L10n.Get("DesktopInput.TargetChanged"));
            slowTarget = focus.Status == AccessibilityStatus.Timeout || focus.NativeStatus == unchecked((int)0x80131505);
            borrow = await gate.AcquireAsync(port, report, token);
            if (borrow is null)
            {
                CheckActive();
                return Retain(InputReason.ClipboardBusy, L10n.Get("DesktopInput.ClipboardBusyCopy")) with { ClipboardWaitExpired = true };
            }
            InputDelivery Borrowed(InputDelivery value) => value with { Restoration = borrow.Restoration };
            borrow.Capture ??= ClipboardDeliveryGate.CaptureAsync(port, () => !borrow.Retired && !token.IsCancellationRequested && !gate.Exiting);
            ClipboardCapture captured;
            try { captured = await borrow.Capture.WaitAsync(TimeSpan.FromSeconds(2), gate.Clock, token); }
            catch (TimeoutException)
            {
                borrow.Report(ClipboardOperation.Snapshot, DiagnosticCode.Failed, budget: 2000);
                return Borrowed(Retain(InputReason.ClipboardBusy, L10n.Get("DesktopInput.ClipboardBusyCopy")));
            }
            if (captured.Changed) return Borrowed(Retain(InputReason.ClipboardChanged, L10n.Get("DesktopInput.ClipboardChanged")));
            CheckActive();
            long expected = borrow.Sequence >= 0 ? borrow.Sequence : captured.Sequence;
            borrow.Write = port.ClipboardAsync(() =>
            {
                if (borrow.Retired || token.IsCancellationRequested || gate.Exiting) return new ClipboardWrite(false, -1);
                return port.ClipboardSequence != expected ? new ClipboardWrite(false, -1, true) : port.Write(text);
            });
            ClipboardWrite write;
            try { write = await borrow.Write.WaitAsync(TimeSpan.FromMilliseconds(500), gate.Clock, token); }
            catch (TimeoutException)
            {
                borrow.Report(ClipboardOperation.Write, DiagnosticCode.Failed, budget: 500);
                return Borrowed(Retain(InputReason.ClipboardBusy, L10n.Get("DesktopInput.ClipboardBusyCopy")));
            }
            if (write.Sequence >= 0) borrow.Sequence = write.Sequence;
            if (!write.Success) return Borrowed(write.Changed
                ? Retain(InputReason.ClipboardChanged, L10n.Get("DesktopInput.ClipboardChanged"))
                : Retain(InputReason.ClipboardBusy, L10n.Get("DesktopInput.ClipboardBusyCopy")));
            InputDelivery result;
            try
            {
                while (true)
                {
                    released = await keys.WaitAsync(port.ShortcutHeld, active, token);
                    CheckActive();
                    if (!released) { result = Retain(InputReason.ShortcutHeld, L10n.Get("DesktopInput.ShortcutHeld")); break; }
                    if (!port.SameTarget(target.Value)) { result = Retain(InputReason.TargetChanged, L10n.Get("DesktopInput.TargetChanged")); break; }
                    if (port.ClipboardSequence != write.Sequence) { result = Retain(InputReason.ClipboardChanged, L10n.Get("DesktopInput.ClipboardChanged")); break; }
                    var dispatch = port.Paste();
                    if (dispatch != InputDispatch.Held)
                    {
                        dispatched = dispatch is InputDispatch.Sent or InputDispatch.Partial;
                        result = dispatch != InputDispatch.Sent ? Retain(InputReason.PasteRejected, L10n.Get("DesktopInput.PasteRejected"))
                            : new(true, false, L10n.Get("DesktopInput.PasteAttempted"), InputReason.PasteDispatched, accessibility, application);
                        break;
                    }
                    if (!await keys.PauseAsync(token)) { result = Retain(InputReason.ShortcutHeld, L10n.Get("DesktopInput.ShortcutHeld")); break; }
                }
            }
            catch (ExternalException) { result = Retain(InputReason.ClipboardBusy, L10n.Get("DesktopInput.ClipboardBusyCopy")); }
            return Details(result with { Restoration = borrow.Restoration });
        }
        catch (ExternalException)
        {
            return Retain(InputReason.ClipboardBusy, L10n.Get("DesktopInput.ClipboardBusyCopy")) with { Restoration = borrow?.Restoration };
        }
        finally { if (borrow is not null) gate.Finish(borrow, dispatched, slowTarget); }
    }
}
