using System.Runtime.InteropServices;
using System.Windows.Threading;

namespace Verbic;

// Clipboard COM objects are created, materialized, restored and released on this one apartment.
// A timed-out client leaves its operation here; it never creates a replacement thread.
internal sealed class ClipboardSta
{
    internal static readonly ClipboardSta Shared = new();
    readonly Lazy<Task<Dispatcher>> dispatcher;
    readonly TaskCompletionSource stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal ClipboardSta() => dispatcher = new(Start);
    Task? closing;
    internal nint Window { get; private set; }
    [DllImport("ole32.dll")] static extern int OleInitialize(nint reserved);
    [DllImport("ole32.dll")] static extern void OleUninitialize();

    Task<Dispatcher> Start()
    {
        var ready = new TaskCompletionSource<Dispatcher>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            bool initialized = false;
            try
            {
                Marshal.ThrowExceptionForHR(OleInitialize(0));
                initialized = true;
                using var window = new System.Windows.Interop.HwndSource(new("Verbic clipboard")
                { ParentWindow = new nint(-3), WindowStyle = 0, Width = 0, Height = 0 });
                Window = window.Handle;
                ready.SetResult(Dispatcher.CurrentDispatcher);
                Dispatcher.Run();
            }
            catch (Exception error) { ready.TrySetException(error); }
            finally { if (initialized) OleUninitialize(); stopped.TrySetResult(); }
        }) { IsBackground = true, Name = "Verbic clipboard" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return ready.Task;
    }

    internal async Task<T> InvokeAsync<T>(Func<T> action)
    {
        var owner = await dispatcher.Value.ConfigureAwait(false);
        return await owner.InvokeAsync(action).Task.ConfigureAwait(false);
    }

    // Called only after the borrow chain drains. A blocked native call keeps this background
    // thread alive until process exit; shutdown never waits for it beyond the shared exit budget.
    internal Task CloseAsync() => closing ??= CloseCoreAsync();
    async Task CloseCoreAsync()
    {
        if (!dispatcher.IsValueCreated) return;
        var owner = await dispatcher.Value.ConfigureAwait(false);
        await owner.InvokeAsync(() => owner.BeginInvokeShutdown(DispatcherPriority.Background)).Task.ConfigureAwait(false);
        await stopped.Task.ConfigureAwait(false);
    }
}
