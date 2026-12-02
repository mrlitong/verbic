using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Verbic;
using Forms = System.Windows.Forms;

internal static partial class Program
{
    // Called only after ClipboardRoundtripChecks' GitHub-hosted desktop guard.
    static async Task ClipboardContentionChecks(ClipboardSta sta)
    {
        foreach (string scenario in new[] { "reader", "reader-after-publication", "timeout", "new-copy", "rejected", "copy-before-paste" })
        {
            // Use an external publisher. Its flushed data survives shutdown, without an OLE
            // owner on the production STA that would need to service WM_DESTROYCLIPBOARD.
            var publisher = new ClipboardSta();
            await publisher.InvokeAsync(() => { Forms.Clipboard.SetDataObject(ClipboardFixture("original fixture"), true, 0, 0); return true; });
            await publisher.CloseAsync();
            using var held = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            Task? locker = null;
            var port = new ClipboardOnlyPort(NewClipboardPort());
            Action startReader = () =>
            {
                locker = Task.Run(() =>
                {
                    using var owner = new Forms.Form();
                    var timer = Stopwatch.StartNew();
                    while (!OpenClipboard(owner.Handle))
                    {
                        if (timer.ElapsedMilliseconds > 2000) throw new Exception("fixture cannot acquire clipboard lock");
                        Thread.Sleep(1);
                    }
                    try
                    {
                        held.Set();
                        release.Wait(scenario == "timeout" ? 5000 : 80);
                        if (scenario == "new-copy")
                        {
                            if (!EmptyClipboard()) throw new Exception("fixture cannot replace clipboard");
                            byte[] bytes = Encoding.Unicode.GetBytes("new user copy\0");
                            nint handle = GlobalAlloc(0x42, (nuint)bytes.Length);
                            nint memory = GlobalLock(handle);
                            Marshal.Copy(bytes, 0, memory, bytes.Length); GlobalUnlock(handle);
                            if (SetClipboardData(13, handle) == 0) { GlobalFree(handle); throw new Exception("fixture copy failed"); }
                        }
                    }
                    finally { CloseClipboard(); }
                });
                if (!held.Wait(2000)) throw new Exception("fixture reader did not acquire the lock");
            };
            if (scenario is "reader" or "timeout" or "new-copy") port.BeforeWrite = startReader;
            if (scenario == "reader-after-publication") port.AfterWrite = startReader;
            if (scenario == "rejected")
            {
                port.Dispatch = InputDispatch.Rejected;
                port.AfterWrite = () => Check(Forms.Clipboard.GetText() == "口述 😀 transcript", "native publication preserves exact Unicode text");
            }
            if (scenario == "copy-before-paste") port.AfterWrite = () => SetNativeText("new user copy");
            var gate = new ClipboardDeliveryGate();
            try
            {
                var result = await InputDeliveryFlow.InsertAsync(port, "口述 😀 transcript", () => true, clipboardGate: gate);
                if (scenario == "timeout")
                {
                    Check(!release.IsSet && !result.Sent && result.Code == InputReason.ClipboardBusy,
                        "a still-locked clipboard stops delivery within the existing write deadline");
                }
                release.Set();
                if (locker is not null) await locker;
                await gate.BeginExitAsync();
                var restored = await result.Restoration!;
                Console.WriteLine($"Contention {scenario}: sent={result.Sent}; reason={result.Code}; restore={restored}");
                if (scenario is "reader" or "reader-after-publication")
                    Check(result.Sent && restored == ClipboardRestoreStatus.Restored,
                        "a competing reader delays publication but does not cause Changed or lose the snapshot");
                else if (scenario == "rejected")
                    Check(!result.Sent && restored == ClipboardRestoreStatus.Restored,
                        "published text is conditionally restored when paste is rejected");
                else if (scenario is "new-copy" or "copy-before-paste")
                    Check(!result.Sent && result.Code == InputReason.ClipboardChanged && restored == ClipboardRestoreStatus.Changed,
                        scenario + ": a genuine copy is never adopted as our generation");
                await sta.InvokeAsync(() =>
                {
                    if (scenario is "new-copy" or "copy-before-paste")
                        Check(Forms.Clipboard.GetText() == "new user copy", scenario + ": the new copy survives");
                    else VerifyClipboardFixture("original fixture");
                    return true;
                });
            }
            finally
            {
                release.Set();
                if (locker is not null) await locker;
                await gate.BeginExitAsync();
            }
        }
        await sta.InvokeAsync(() => { Forms.Clipboard.SetDataObject(ClipboardFixture("original fixture"), true, 0, 0); return true; });
    }
}
