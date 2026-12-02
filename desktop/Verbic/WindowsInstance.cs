using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Verbic;

// One app per Windows session: the mutex "Local\Verbic.Desktop", the WPF client's name, so the old and
// new versions also exclude each other. A second launch sets the named event "<name>.Show" instead of
// exiting silently (decision 7), and the running app shows its main window. The event exists from the
// moment the mutex is owned, before Avalonia starts, so no request is lost while the app starts up.
// The offscreen, self-test, cloud and key import entries never take either.
internal sealed class WindowsInstance : IDisposable
{
    public const string Name = @"Local\Verbic.Desktop";
    readonly Mutex mutex;
    readonly EventWaitHandle show;

    WindowsInstance(Mutex mutex, EventWaitHandle show) { this.mutex = mutex; this.show = show; }

    // Null when another process (or an earlier, still open lock) owns the name.
    public static WindowsInstance? TryAcquire(string name)
    {
        var mutex = new Mutex(true, name, out bool created);
        if (!created) { mutex.Dispose(); return null; }
        return new WindowsInstance(mutex, new EventWaitHandle(false, EventResetMode.AutoReset, ShowEvent(name)));
    }

    // From the second launch: ask the running app to show its main window. grantForeground runs first:
    // the running app is a background process, and Windows lets it bring its window to the front only
    // if a process that may set the foreground (this launch, started by the user from Explorer) allows
    // it beforehand (AllowSetForegroundWindow); otherwise the window only flashes in the taskbar.
    // False when nothing listens (an older version without the event, or the first instance just exited).
    public static bool RequestShow(string name, Action grantForeground)
    {
        EventWaitHandle show;
        try { show = EventWaitHandle.OpenExisting(ShowEvent(name)); }
        catch (WaitHandleCannotBeOpenedException) { return false; }
        using (show)
        {
            grantForeground();
            return show.Set();
        }
    }

    [DllImport("user32.dll", SetLastError = true)] static extern bool AllowSetForegroundWindow(int processId);

    // The running app: the other processes of this executable in this session (the instance holding the
    // lock; an older WPF version of the same name gets the grant too and simply ignores it). The grant
    // goes to those process IDs only, not ASFW_ANY, so no unrelated background process can take the
    // foreground before the user's next input. No peer found (a renamed executable): no grant.
    public static void AllowRunningAppToForeground()
    {
        using var current = Process.GetCurrentProcess();
        var all = Process.GetProcessesByName(current.ProcessName);
        try
        {
            foreach (int id in Peers(current.Id, current.SessionId, all.Select(p => (p.Id, p.SessionId))))
                AllowSetForegroundWindow(id);
        }
        finally { foreach (var process in all) process.Dispose(); }
    }

    internal static int[] Peers(int self, int session, IEnumerable<(int Id, int SessionId)> processes)
        => processes.Where(p => p.Id != self && p.SessionId == session).Select(p => p.Id).ToArray();

    static string ShowEvent(string name) => name + ".Show";

    // AppPlatform.ShowRequests: each request runs show on the app's UI context until disposed.
    public IDisposable Listen(SynchronizationContext? context, Action show)
    {
        ArgumentNullException.ThrowIfNull(context);
        var registration = ThreadPool.RegisterWaitForSingleObject(this.show, (_, _) => context.Post(_ => show(), null), null, Timeout.Infinite, executeOnlyOnce: false);
        return new Registration(registration);
    }

    sealed class Registration(RegisteredWaitHandle registration) : IDisposable
    {
        public void Dispose() => registration.Unregister(null);
    }

    public void Dispose()
    {
        // Owned by the thread that created it (Main); a release elsewhere would throw, and closing the
        // handle without a release still frees the name when the process ends.
        try { mutex.ReleaseMutex(); }
        catch (ApplicationException) { }
        mutex.Dispose();
        show.Dispose();
    }
}
