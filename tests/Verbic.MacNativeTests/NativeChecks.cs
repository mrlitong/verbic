using System.Runtime.InteropServices;

namespace Verbic;

sealed class NativeChecks : ISelfTestSuite
{
    public string Name => "native";

    public void Run(Report report)
    {
        report.Check(File.Exists(Path.Combine(AppContext.BaseDirectory, "libVerbicNative.dylib")), "libVerbicNative.dylib is next to the managed assemblies");
        string version = MacNative.Version;
        report.Check(version == MacNative.ExpectedVersion, "native library version matches the bindings", version);
        nint library = NativeLibrary.Load(Path.Combine(AppContext.BaseDirectory, "libVerbicNative.dylib"));
        try
        {
            foreach (string symbol in new[] { "verbic_output_volume_open", "verbic_output_volume_read", "verbic_output_volume_write",
                "verbic_output_volume_watch", "verbic_output_volume_changed", "verbic_output_volume_unwatch" })
                report.Check(NativeLibrary.TryGetExport(library, symbol, out _), "output-volume binding is exported: " + symbol);
        }
        finally { NativeLibrary.Free(library); }
        report.Check(MacNative.TakeString(0) is null, "null native string is returned as null");
        // Appearance changes and other main-loop deliveries depend on this in console hosts.
        report.Check(MacNative.RunMainLoop(TimeSpan.Zero), "managed entry point runs on the macOS main thread");
        bool background = true;
        var thread = new Thread(() => background = MacNative.RunMainLoop(TimeSpan.Zero));
        thread.Start(); thread.Join();
        report.Check(!background, "main run loop refuses other threads");
    }
}
