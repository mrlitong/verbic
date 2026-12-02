using System.Globalization;

namespace Verbic;

internal enum ShortcutDiagnosticKind { Unknown, CandidateStarted, CandidateConfirmed, CandidateCancelled, StateRepaired, HookRenewalFailed, QuietHookRenewed, PowerResume, SessionChange, TapStarted, TapStartFailed, TapReinstalled, TapUpgraded, PermissionRevoked, TapReenabled, TapReenableFailed, CandidateHeld, CandidateReleased }
internal enum ShortcutDiagnosticReason { Unknown, OtherKey, Suspended, ShortcutCapture, RevisionChanged, DispatchExpired, StateRepairTimer, StateRepairKeyEvent, SessionReset, BindingChanged, TapReset, Poll, Timeout, UserInput, PhysicalRelease, StateRepair, Escape }
internal enum ShortcutDiagnosticSource { Unknown, Timer, KeyEvent }
internal enum ShortcutDiagnosticMode { Unknown, Intercepting, ListenOnly }

// Legacy listener strings are a local API. Parse only exact known tokens, never export the string.
internal static class ShortcutDiagnostics
{
    internal static DiagnosticEvent Parse(string message)
    {
        var parts = message.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        string? Field(string name) => parts.Skip(1).FirstOrDefault(p => p.StartsWith(name + "=", StringComparison.Ordinal))?[(name.Length + 1)..];
        var kind = parts.FirstOrDefault() switch
        {
            "candidate-held" => ShortcutDiagnosticKind.CandidateHeld, "candidate-released" => ShortcutDiagnosticKind.CandidateReleased,
            "candidate-started" => ShortcutDiagnosticKind.CandidateStarted, "candidate-confirmed" => ShortcutDiagnosticKind.CandidateConfirmed,
            "candidate-cancelled" => ShortcutDiagnosticKind.CandidateCancelled, "key-state-repaired" => ShortcutDiagnosticKind.StateRepaired,
            "hook-renewal-failed" => ShortcutDiagnosticKind.HookRenewalFailed, "quiet-hook-renewed" => ShortcutDiagnosticKind.QuietHookRenewed,
            "power-resume" => ShortcutDiagnosticKind.PowerResume, "session-change" => ShortcutDiagnosticKind.SessionChange,
            "tap-started" => ShortcutDiagnosticKind.TapStarted, "tap-start-failed" => ShortcutDiagnosticKind.TapStartFailed,
            "tap-reinstalled" => ShortcutDiagnosticKind.TapReinstalled, "tap-upgraded" => ShortcutDiagnosticKind.TapUpgraded,
            "permission-revoked" => ShortcutDiagnosticKind.PermissionRevoked, "tap-reenabled" => ShortcutDiagnosticKind.TapReenabled,
            "tap-reenable-failed" => ShortcutDiagnosticKind.TapReenableFailed, _ => ShortcutDiagnosticKind.Unknown,
        };
        var reason = Field("reason") switch
        {
            "physical-release" => ShortcutDiagnosticReason.PhysicalRelease, "state-repair" => ShortcutDiagnosticReason.StateRepair,
            "escape" => ShortcutDiagnosticReason.Escape, "other-key" => ShortcutDiagnosticReason.OtherKey, "suspended" => ShortcutDiagnosticReason.Suspended,
            "shortcut-capture" => ShortcutDiagnosticReason.ShortcutCapture, "revision-changed" => ShortcutDiagnosticReason.RevisionChanged,
            "dispatch-expired" => ShortcutDiagnosticReason.DispatchExpired, "state-repair-timer" => ShortcutDiagnosticReason.StateRepairTimer,
            "state-repair-key-event" => ShortcutDiagnosticReason.StateRepairKeyEvent, "session-reset" => ShortcutDiagnosticReason.SessionReset,
            "binding-changed" => ShortcutDiagnosticReason.BindingChanged, "tap-reset" => ShortcutDiagnosticReason.TapReset,
            "poll" => ShortcutDiagnosticReason.Poll, "timeout" => ShortcutDiagnosticReason.Timeout,
            "user-input" => ShortcutDiagnosticReason.UserInput, _ => ShortcutDiagnosticReason.Unknown,
        };
        return new(DiagnosticArea.Shortcut, DiagnosticCode.Stage)
        {
            ShortcutHeld = bool.TryParse(Field("held"), out bool held) ? held : null,
            ElapsedMs = long.TryParse(Field("elapsed-ms"), NumberStyles.None, CultureInfo.InvariantCulture, out long elapsed) ? elapsed : null,
            Shortcut = kind, ShortcutReason = reason,
            ShortcutSource = Field("source") switch { "timer" => ShortcutDiagnosticSource.Timer, "key-event" => ShortcutDiagnosticSource.KeyEvent, _ => ShortcutDiagnosticSource.Unknown },
            ShortcutStage = Field("stage") switch { "pressed" => ShortcutActivationKind.Pressed, "confirmed" => ShortcutActivationKind.Confirmed, "held" => ShortcutActivationKind.Held, "released" => ShortcutActivationKind.Released, _ => null },
            ShortcutMode = Field("mode") switch { "intercepting" => ShortcutDiagnosticMode.Intercepting, "listen-only" => ShortcutDiagnosticMode.ListenOnly, _ => ShortcutDiagnosticMode.Unknown },
            SourceAt = DateTimeOffset.TryParseExact(Field("event-at"), "O", CultureInfo.InvariantCulture, DateTimeStyles.None, out var at) ? at : null,
            Candidate = long.TryParse(Field("candidate"), NumberStyles.None, CultureInfo.InvariantCulture, out long candidate) ? candidate : null,
            HResult = int.TryParse(Field("win32") ?? Field("code"), NumberStyles.Integer, CultureInfo.InvariantCulture, out int code) ? code : null,
        };
    }
}
