using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;

// Resolve libVerbicNative.dylib only next to the managed assemblies, never from system paths.
[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]

namespace Verbic;

// Shared conventions for every binding file: P/Invoke only Library, take ownership of
// returned strings with TakeString, and raise managed events through Dispatch.
internal static partial class MacNative
{
    public const string Library = "VerbicNative";
    public const string ExpectedVersion = "0.1.0";

    public static string Version => TakeString(verbic_native_version()) ?? "";

    // Copies a UTF-8 string returned by the library and releases (and wipes) the native buffer.
    public static string? TakeString(nint pointer)
    {
        if (pointer == 0) return null;
        try { return Marshal.PtrToStringUTF8(pointer); }
        finally { verbic_free(pointer); }
    }

    // Native callbacks must not let exceptions unwind into Swift frames. Without a context the
    // handler runs on the calling native thread; failures are rethrown on the thread pool so
    // they surface as ordinary unhandled exceptions.
    public static void Dispatch(SynchronizationContext? context, Action action)
    {
        if (context is not null) { context.Post(_ => action(), null); return; }
        try { action(); }
        catch (Exception error)
        {
            var captured = ExceptionDispatchInfo.Capture(error);
            ThreadPool.QueueUserWorkItem(_ => captured.Throw());
        }
    }

    // Runs the main run loop so console hosts receive main-thread deliveries such as
    // appearance changes. Returns false when not called on the main thread.
    public static bool RunMainLoop(TimeSpan duration) => verbic_native_run_main_loop(duration.TotalSeconds) == 0;

    [LibraryImport(Library)] private static partial nint verbic_native_version();
    [LibraryImport(Library)] internal static partial void verbic_free(nint pointer);
    [LibraryImport(Library)] private static partial int verbic_native_run_main_loop(double seconds);
}
