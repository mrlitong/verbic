namespace Verbic;

public enum ShortcutActivationKind { Pressed, Confirmed, Cancelled, Held, Released }
// Id identifies a physical gesture through its terminal release/cancellation, not a toggle.
// Held distinguishes a confirmed hold from a tap, including repaired releases.
public readonly record struct ShortcutActivation(long Id, ShortcutActivationKind Kind, long PressedAt, long At, bool Held = false)
{
    public static readonly TimeSpan HoldThreshold = TimeSpan.FromMilliseconds(300);
}
