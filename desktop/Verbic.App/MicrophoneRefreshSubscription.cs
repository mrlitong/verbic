using System.Runtime.InteropServices;
using Avalonia.Threading;

namespace Verbic;

// One property query in flight and at most one rerun. Native calls cannot be cancelled;
// shutdown unregisters notifications and ignores their eventual results without waiting.
internal sealed class MicrophoneRefreshSubscription : IDisposable
{
    readonly AppState state;
    readonly IDisposable? subscription;
    int posted;
    volatile bool disposed;
    bool running, rerun;
    internal Task Completion { get; private set; } = Task.CompletedTask;

    public MicrophoneRefreshSubscription(AppState state, Func<Action, IDisposable>? watch)
    {
        this.state = state;
        state.MicrophoneRefresh = this;
        try { subscription = watch?.Invoke(Changed); }
        catch (Exception error) { Record(error); }
        // Registration failure does not prevent enumeration or disable usable devices.
        Request();
    }
    void Changed()
    {
        if (disposed || Interlocked.Exchange(ref posted, 1) != 0) return;
        Dispatcher.UIThread.Post(() =>
        {
            Interlocked.Exchange(ref posted, 0);
            Request();
        });
    }
    public void Request()
    {
        if (disposed) return;
        if (running) { rerun = true; return; }
        running = true;
        Completion = RunAsync();
    }
    async Task RunAsync()
    {
        try
        {
            do
            {
                rerun = false;
                var read = await Task.Run(state.ReadMicrophones);
                if (disposed) return;
                // A notification received during enumeration invalidates that snapshot.
                // Never publish it over a more recent request. UI owns all these flags.
                if (!rerun) state.ApplyMicrophones(read);
            } while (rerun);
        }
        finally { running = false; }
    }
    public void RefreshForMenu()
    {
        if (disposed) return;
        // Mac HAL's first call is prewarmed off-thread; measured hot queries are sub-ms.
        // Never overlap that first call, or fall back to a cold query on the UI thread.
        if (state.Platform == PlatformKind.MacOS && state.MicrophonesReady && !running)
            state.ApplyMicrophones(state.ReadMicrophones());
        else Request();
    }
    void Record(Exception error) => LocalDiagnostics.Record(state.Folder, DiagnosticEvent.FailureEvent(DiagnosticArea.Microphone, error));
    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        try { subscription?.Dispose(); }
        catch (COMException error) { Record(error); }
    }
}
