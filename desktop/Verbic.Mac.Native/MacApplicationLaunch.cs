using System.Runtime.InteropServices;
namespace Verbic;

// Owned by the head until its desktop loop returns. The native decorator restores Avalonia's
// delegate before completing Ready. No AppKit launch or login registration in the constructor.
internal sealed unsafe partial class MacApplicationLaunch : IDisposable
{
    readonly TaskCompletionSource<bool> ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    GCHandle handle;
    public Task<bool> Ready => ready.Task;
    public static bool IsLoginEvent => verbic_launch_is_login_event() != 0;

    public void Install()
    {
        handle = GCHandle.Alloc(this);
        if (verbic_launch_observe(&OnLaunch, GCHandle.ToIntPtr(handle)) != 0)
            throw new InvalidOperationException("The application launch delegate is unavailable.");
    }

    [UnmanagedCallersOnly]
    static void OnLaunch(nint context, int background)
    {
        var launch = (MacApplicationLaunch)GCHandle.FromIntPtr(context).Target!;
        launch.ready.TrySetResult(background != 0);
    }

    public void Dispose()
    {
        verbic_launch_unobserve();
        if (handle.IsAllocated) handle.Free();
    }

    [LibraryImport(MacNative.Library)] private static partial int verbic_launch_observe(delegate* unmanaged<nint, int, void> callback, nint context);
    [LibraryImport(MacNative.Library)] private static partial void verbic_launch_unobserve();
    [LibraryImport(MacNative.Library)] private static partial int verbic_launch_is_login_event();
}
