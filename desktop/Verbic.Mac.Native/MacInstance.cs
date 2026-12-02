using System.Runtime.InteropServices;

namespace Verbic;

// The running app listens for "show the main window" requests; a second launch sends one
// (Program) before it exits. Requests arrive through the main run loop and are raised on the
// given context (the Avalonia UI thread), like MacAppearance.
internal sealed unsafe partial class MacInstance : IDisposable
{
    readonly SynchronizationContext? context;
    GCHandle handle;
    long token;

    public event Action? ShowRequested;

    public MacInstance(SynchronizationContext? context = null)
    {
        this.context = context;
        handle = GCHandle.Alloc(this);
        token = verbic_instance_observe_show(&OnShow, GCHandle.ToIntPtr(handle));
        if (token == 0) { handle.Free(); throw new InvalidOperationException("Show request observer registration failed."); }
    }

    // Sent by a second launch to the instance holding the lock.
    public static void RequestShow() => verbic_instance_post_show();

    [UnmanagedCallersOnly]
    static void OnShow(nint context, int _)
    {
        if (GCHandle.FromIntPtr(context).Target is MacInstance instance)
            MacNative.Dispatch(instance.context, () => instance.ShowRequested?.Invoke());
    }

    public void Dispose()
    {
        if (token == 0) return;
        verbic_instance_unobserve(token);
        token = 0;
        handle.Free();
    }

    [LibraryImport(MacNative.Library)] private static partial void verbic_instance_post_show();
    [LibraryImport(MacNative.Library)] private static partial long verbic_instance_observe_show(delegate* unmanaged<nint, int, void> callback, nint context);
    [LibraryImport(MacNative.Library)] private static partial int verbic_instance_unobserve(long token);
}
