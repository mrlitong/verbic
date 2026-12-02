using System.Runtime.InteropServices;

namespace Verbic;

// Follows the system Dark/Light appearance. Changes arrive through the main run loop: on the
// main (Avalonia UI) thread when no context is given, otherwise posted to the context.
// Console hosts receive nothing unless the main thread runs MacNative.RunMainLoop.
internal sealed unsafe partial class MacAppearance : IDisposable
{
    readonly SynchronizationContext? context;
    GCHandle handle;
    long token;

    public static bool ReduceMotion => verbic_appearance_reduce_motion() != 0;

    public static bool IsDark => verbic_appearance_is_dark() != 0;

    // Raised with the new is-dark value.
    public event Action<bool>? Changed;

    public MacAppearance(SynchronizationContext? context = null)
    {
        this.context = context;
        handle = GCHandle.Alloc(this);
        token = verbic_appearance_observe(&OnChanged, GCHandle.ToIntPtr(handle));
        if (token == 0) { handle.Free(); throw new InvalidOperationException("Appearance observer registration failed."); }
    }

    [UnmanagedCallersOnly]
    static void OnChanged(nint context, int isDark)
    {
        if (GCHandle.FromIntPtr(context).Target is MacAppearance appearance)
            MacNative.Dispatch(appearance.context, () => appearance.Changed?.Invoke(isDark != 0));
    }

    // Native removal waits for a running callback, so the handle can be freed right after.
    // Do not dispose while blocking the main thread inside a callback's synchronous wait.
    public void Dispose()
    {
        if (token == 0) return;
        verbic_appearance_unobserve(token);
        token = 0;
        handle.Free();
    }

    [LibraryImport(MacNative.Library)] private static partial int verbic_appearance_is_dark();
    [LibraryImport(MacNative.Library)] private static partial int verbic_appearance_reduce_motion();
    [LibraryImport(MacNative.Library)] private static partial long verbic_appearance_observe(delegate* unmanaged<nint, int, void> callback, nint context);
    [LibraryImport(MacNative.Library)] private static partial int verbic_appearance_unobserve(long token);
}
