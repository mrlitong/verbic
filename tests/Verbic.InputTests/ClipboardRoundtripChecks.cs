using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using Verbic;
using Forms = System.Windows.Forms;

internal static partial class Program
{
    [DllImport("user32.dll")] static extern nint GetProcessWindowStation();
    [DllImport("user32.dll")] static extern nint GetThreadDesktop(uint thread);
    [DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();
    [DllImport("user32.dll", EntryPoint = "GetUserObjectInformationW", SetLastError = true)]
    static extern bool UserObjectFlags(nint handle, int index, out UserObjectFlagInfo flags, uint length, out uint needed);
    [DllImport("user32.dll", EntryPoint = "GetUserObjectInformationW", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool UserObjectName(nint handle, int index, StringBuilder name, uint length, out uint needed);
    [DllImport("user32.dll", SetLastError = true)] static extern nint OpenInputDesktop(uint flags, bool inherit, uint access);
    [DllImport("user32.dll")] static extern bool CloseDesktop(nint desktop);
    [StructLayout(LayoutKind.Sequential)] struct UserObjectFlagInfo { public int Inherit, Reserved; public uint Flags; }
    [DllImport("user32.dll", SetLastError = true)] static extern bool OpenClipboard(nint window);
    [DllImport("user32.dll")] static extern bool CloseClipboard();
    [DllImport("user32.dll", SetLastError = true)] static extern nint GetClipboardData(uint format);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern uint RegisterClipboardFormat(string name);

    static string ObjectName(nint handle)
    {
        var name = new StringBuilder(256);
        Check(UserObjectName(handle, 2, name, 512, out _), "CI window station/desktop name is available");
        return name.ToString();
    }

    static void VerifyHostedDesktop()
    {
        int session = Process.GetCurrentProcess().SessionId;
        nint station = GetProcessWindowStation();
        Check(UserObjectFlags(station, 1, out var flags, (uint)Marshal.SizeOf<UserObjectFlagInfo>(), out _), "CI window station flags are available");
        string stationName = ObjectName(station), desktopName = ObjectName(GetThreadDesktop(GetCurrentThreadId()));
        bool visible = (flags.Flags & 1) != 0;
        nint input = OpenInputDesktop(0, false, 1); // DESKTOP_READOBJECTS; do not switch or activate a desktop.
        bool accessible = input != 0;
        if (accessible) CloseDesktop(input);
        Console.WriteLine($"CI clipboard preflight: session={session}; station={stationName}; visible={visible}; desktop={desktopName}; inputDesktop={accessible}; userInteractive={Environment.UserInteractive}");
        Check(session > 0 && visible && accessible && Environment.UserInteractive,
            "GitHub-hosted runner has an interactive desktop before any system clipboard access");
    }

    static byte[] ClipboardBytes(string format)
    {
        Check(OpenClipboard(0), "hosted CI can open its system clipboard for raw verification");
        try
        {
            nint handle = GetClipboardData(RegisterClipboardFormat(format));
            Check(handle != 0, format + ": native clipboard format exists");
            int size = checked((int)GlobalSize(handle));
            nint memory = GlobalLock(handle);
            Check(memory != 0, format + ": native clipboard bytes can be locked");
            try { var bytes = new byte[size]; Marshal.Copy(memory, bytes, 0, size); return bytes; }
            finally { GlobalUnlock(handle); }
        }
        finally { CloseClipboard(); }
    }

    const string FixtureBinaryFormat = "Verbic.Test.ClipboardFixture";
    static Forms.DataObject ClipboardFixture(string text)
    {
        var data = new Forms.DataObject(Forms.DataFormats.UnicodeText, text);
        data.SetData(Forms.DataFormats.Html, false, "<b>" + text + "</b>");
        data.SetData(Forms.DataFormats.Rtf, false, @"{\rtf1 " + text + "}");
        data.SetData(FixtureBinaryFormat, false, new MemoryStream(new byte[] { 0, 1, 2, 127, 255 }));
        return data;
    }

    static void VerifyClipboardFixture(string text)
    {
        Check(Forms.Clipboard.GetText() == text && Forms.Clipboard.GetText(Forms.TextDataFormat.Html) == "<b>" + text + "</b>"
            && Forms.Clipboard.GetText(Forms.TextDataFormat.Rtf) == @"{\rtf1 " + text + "}",
            "real clipboard retains UnicodeText, HTML and RTF content after the roundtrip");
        Check(ClipboardBytes(FixtureBinaryFormat).SequenceEqual(new byte[] { 0, 1, 2, 127, 255 }), "real clipboard retains the original binary format");
    }

    static async Task<bool> ClipboardRoundtripChecks()
    {
        // A GITHUB_ACTIONS flag alone would also enable this on the user's workstation runner.
        if (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true"
            || Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") != "github-hosted")
        {
            Console.WriteLine("SKIP real clipboard roundtrip: requires GITHUB_ACTIONS=true on a GitHub-hosted Windows VM; local and workstation clipboards are never accessed.");
            return false;
        }
        var sta = ClipboardSta.Shared;
        await sta.InvokeAsync(VerifyHostedDesktopAction);
        // Exercise the production Port; only focus and key dispatch are simulated.
        var port = NewClipboardPort();
        IInputClipboardSnapshot? snapshot = null;
        try
        {
            await sta.InvokeAsync(() =>
            {
                Forms.Clipboard.SetDataObject(ClipboardFixture("original fixture"), true, 0, 0);
                VerifyClipboardFixture("original fixture");
                snapshot = port.Snapshot();
                Check(snapshot is not null, "production Snapshot captures the real multi-format clipboard");
                var write = port.Write("transcript fixture");
                Console.WriteLine($"Production Port.Write: success={write.Success}; sequence={write.Sequence}; current={port.ClipboardSequence}; changed={write.Changed}");
                Check(write.Success && write.Sequence == port.ClipboardSequence, "production Port.Write returns the sequence of its fully published generation");
                foreach (string name in new[] { "CanIncludeInClipboardHistory", "CanUploadToCloudClipboard" })
                    Check(ClipboardBytes(name).SequenceEqual(new byte[4]), name + ": real system clipboard contains exactly DWORD zero");
                Check(snapshot!.Restore(), "production Snapshot.Restore writes the real clipboard back");
                VerifyClipboardFixture("original fixture");
                return true;
            });
            await ClipboardContentionChecks(sta);
            // Production creates a fresh port for every dictation. Repeat after full restoration.
            for (int segment = 0; segment < 3; segment++)
            {
                var consecutiveGate = new ClipboardDeliveryGate();
                var nextPort = NewClipboardPort();
                var consecutive = await InputDeliveryFlow.InsertAsync(new ClipboardOnlyPort(nextPort),
                    $"consecutive transcript {segment}", () => true, clipboardGate: consecutiveGate);
                Console.WriteLine($"Consecutive {segment}: sent={consecutive.Sent}; reason={consecutive.Code}");
                await consecutiveGate.BeginExitAsync();
                Check(consecutive.Sent, "a fresh production port dispatches after the preceding clipboard restoration");
                Check(await consecutive.Restoration! == ClipboardRestoreStatus.Restored, "each consecutive delivery restores the original fixture");
                await sta.InvokeAsync(() => { VerifyClipboardFixture("original fixture"); return true; });
            }
            await sta.InvokeAsync(() =>
            {
                const string markerFormat = "Verbic.Test.Borrow";
                var legacy = new Forms.DataObject(Forms.DataFormats.UnicodeText, "lock fixture");
                legacy.SetData(markerFormat, false, new MemoryStream(new byte[16]));
                Forms.Clipboard.SetDataObject(legacy, true, 0, 0);
                var published = Forms.Clipboard.GetDataObject()!;
                using var locked = new ManualResetEventSlim();
                using var release = new ManualResetEventSlim();
                var locker = Task.Run(() =>
                {
                    if (!OpenClipboard(0)) throw new Exception("fixture lock unavailable");
                    locked.Set();
                    try { release.Wait(); } finally { CloseClipboard(); }
                });
                try
                {
                    Check(locked.Wait(TimeSpan.FromSeconds(2)), "another thread holds the clipboard read lock");
                    long before = port.ClipboardSequence;
                    bool read = Forms.DataObjectExtensions.TryGetData(published, markerFormat, autoConvert: false, out MemoryStream? marker);
                    Check(!read && marker is null && port.ClipboardSequence == before,
                        "WinForms silently fails marker read under contention without a clipboard change");
                }
                finally { release.Set(); locker.GetAwaiter().GetResult(); }
                return true;
            });
            bool allConsecutiveSent = true;
            foreach (bool native in new[] { false, true })
            {
                await sta.InvokeAsync(() =>
                {
                    if (native) SetNativeText("native original");
                    else Forms.Clipboard.SetText("OLE original");
                    return true;
                });
                var timedGate = new ClipboardDeliveryGate();
                for (int segment = 0; segment < 3; segment++)
                {
                    var consecutive = await InputDeliveryFlow.InsertAsync(new ClipboardOnlyPort(NewClipboardPort()),
                        $"timed transcript {segment}", () => true, clipboardGate: timedGate);
                    var restored = await consecutive.Restoration!;
                    Console.WriteLine($"Timed native={native} segment={segment}: sent={consecutive.Sent}; reason={consecutive.Code}; restore={restored}");
                    allConsecutiveSent &= consecutive.Sent;
                    // Deliberately no readback: daily use leaves restored data untouched before the next snapshot.
                }
                await timedGate.BeginExitAsync();
            }
            Check(allConsecutiveSent, "untouched restored OLE/native clipboard supports consecutive timed deliveries");
            await sta.InvokeAsync(() => { Forms.Clipboard.SetDataObject(ClipboardFixture("original fixture"), true, 0, 0); return true; });
            // Only focus and key dispatch are simulated. Every clipboard effect is the production port.
            var gate = new ClipboardDeliveryGate();
            var result = await InputDeliveryFlow.InsertAsync(new ClipboardOnlyPort(port), "second transcript", () => true, clipboardGate: gate);
            Check(result.Sent, "real clipboard delivery reaches simulated dispatch without a fallback card");
            long owned = port.ClipboardSequence;
            await sta.InvokeAsync(() => { Forms.Clipboard.SetDataObject(ClipboardFixture("new copy fixture"), true, 0, 0); return true; });
            Check(port.ClipboardSequence != owned, "a real subsequent copy changes the clipboard sequence");
            await gate.BeginExitAsync();
            Check(await result.Restoration! == ClipboardRestoreStatus.Changed, "production conditional restoration detects the subsequent real copy");
            await sta.InvokeAsync(() => { VerifyClipboardFixture("new copy fixture"); return true; });
            return true;
        }
        finally
        {
            await sta.InvokeAsync(() => { snapshot?.Dispose(); Forms.Clipboard.Clear(); return true; });
            await sta.CloseAsync();
        }
    }

    [DllImport("user32.dll")] static extern bool EmptyClipboard();
    [DllImport("user32.dll")] static extern nint SetClipboardData(uint format, nint memory);
    [DllImport("kernel32.dll")] static extern nint GlobalAlloc(uint flags, nuint bytes);
    [DllImport("kernel32.dll")] static extern nint GlobalFree(nint memory);
    static void SetNativeText(string text)
    {
        using var owner = new Forms.Form();
        Check(OpenClipboard(owner.Handle), "native fixture opens clipboard on hosted VM");
        long inside = 0;
        try
        {
            Check(EmptyClipboard(), "native fixture empties hosted clipboard");
            byte[] bytes = Encoding.Unicode.GetBytes(text + "\0");
            nint handle = GlobalAlloc(0x42, (nuint)bytes.Length);
            nint memory = GlobalLock(handle);
            Marshal.Copy(bytes, 0, memory, bytes.Length);
            GlobalUnlock(handle);
            if (SetClipboardData(13, handle) == 0) { GlobalFree(handle); throw new Exception("native fixture publication failed"); }
            foreach (uint format in new uint[] { 1, 7, 16 })
            {
                byte[] extra = format == 16 ? BitConverter.GetBytes(1033) : Encoding.ASCII.GetBytes(text + "\0");
                nint block = GlobalAlloc(0x42, (nuint)extra.Length);
                nint address = GlobalLock(block);
                Marshal.Copy(extra, 0, address, extra.Length); GlobalUnlock(block);
                if (SetClipboardData(format, block) == 0) { GlobalFree(block); throw new Exception("native fixture format failed"); }
            }
            inside = Native.GetClipboardSequenceNumber();
        }
        finally { CloseClipboard(); }
        Check(inside == Native.GetClipboardSequenceNumber(), "fully materialized text keeps its sequence when the lock closes");
    }

    static IInputDeliveryPort NewClipboardPort() => (IInputDeliveryPort)Activator.CreateInstance(
        typeof(DesktopInput).GetNestedType("Port", BindingFlags.NonPublic)!,
        BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, [Array.Empty<int>(), null], null)!;

    static bool VerifyHostedDesktopAction() { VerifyHostedDesktop(); return true; }

    sealed class ClipboardOnlyPort(IInputDeliveryPort clipboard) : IInputDeliveryPort
    {
        public Action? BeforeWrite, AfterWrite;
        public InputDispatch Dispatch = InputDispatch.Sent;
        public bool ShortcutHeld() => false;
        public InputTarget? Target() => new(1, "clipboard.fixture", false);
        public Task<InputFocus> InspectAsync(InputTarget target) => Task.FromResult(new InputFocus(true, false, AccessibilityStatus.Editable));
        public bool SameTarget(InputTarget target) => true;
        public InputDispatch Paste() => Dispatch; // Never send keys or inspect user focus.
        public long ClipboardSequence => clipboard.ClipboardSequence;
        public IInputClipboardSnapshot? Snapshot() => clipboard.Snapshot();
        public IInputClipboardSnapshot? Snapshot(Func<bool> keepReading) => clipboard.Snapshot(keepReading);
        public ClipboardWrite Write(string text) { BeforeWrite?.Invoke(); var result = clipboard.Write(text); AfterWrite?.Invoke(); return result; }
        public Task<T> ClipboardAsync<T>(Func<T> action) => clipboard.ClipboardAsync(action);
    }
}
