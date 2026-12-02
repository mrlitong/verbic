using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace Verbic;

// Publish one fully materialized clipboard generation while holding its lock. In particular,
// there is no OLE GetData readback that can mistake a competing reader for a new user copy.
internal static class ClipboardWriter
{
    [DllImport("user32.dll")] static extern bool OpenClipboard(nint owner);
    [DllImport("user32.dll")] static extern bool CloseClipboard();
    [DllImport("user32.dll")] static extern bool EmptyClipboard();
    [DllImport("user32.dll")] static extern nint SetClipboardData(uint format, nint memory);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern uint RegisterClipboardFormat(string name);
    [DllImport("kernel32.dll")] static extern nint GlobalAlloc(uint flags, nuint bytes);
    [DllImport("kernel32.dll")] static extern nint GlobalLock(nint memory);
    [DllImport("kernel32.dll")] static extern bool GlobalUnlock(nint memory);
    [DllImport("kernel32.dll")] static extern nint GlobalFree(nint memory);
    [DllImport("kernel32.dll")] static extern uint GetThreadLocale();
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern int WideCharToMultiByte(
        uint codePage, uint flags, string source, int characters, byte[]? destination, int bytes, nint defaultChar, nint usedDefaultChar);

    static byte[] TextBytes(string text, uint codePage)
    {
        int size = WideCharToMultiByte(codePage, 0, text, text.Length, null, 0, 0, 0);
        if (size == 0) throw new ExternalException();
        var bytes = new byte[size];
        if (WideCharToMultiByte(codePage, 0, text, text.Length, bytes, size, 0, 0) == 0)
            throw new ExternalException();
        return bytes;
    }

    internal static ClipboardWrite Write(nint owner, string text)
    {
        var clock = Stopwatch.StartNew();
        long expected = Native.GetClipboardSequenceNumber();
        string terminated = text + '\0';
        // Supplying all text variants and locale prevents CloseClipboard from synthesizing
        // additional formats (and incrementing the sequence after we release the lock).
        (uint Format, byte[] Bytes)[] formats = [
            (RegisterClipboardFormat("CanIncludeInClipboardHistory"), new byte[4]),
            (RegisterClipboardFormat("CanUploadToCloudClipboard"), new byte[4]),
            (16, BitConverter.GetBytes(GetThreadLocale())),
            (7, TextBytes(terminated, 1)), // CP_OEMCP
            (1, TextBytes(terminated, 0)), // CP_ACP
            (13, Encoding.Unicode.GetBytes(terminated))];
        var handles = new nint[formats.Length];
        try
        {
            for (int i = 0; i < formats.Length; i++)
            {
                if (formats[i].Format == 0) return new(false, -1);
                handles[i] = GlobalAlloc(0x42, (nuint)formats[i].Bytes.Length);
                if (handles[i] == 0) return new(false, -1);
                nint memory = GlobalLock(handles[i]);
                if (memory == 0) return new(false, -1);
                try { Marshal.Copy(formats[i].Bytes, 0, memory, formats[i].Bytes.Length); }
                finally { GlobalUnlock(handles[i]); }
            }
            while (!OpenClipboard(owner))
            {
                if (Native.GetClipboardSequenceNumber() != expected) return new(false, -1, true);
                if (clock.ElapsedMilliseconds >= 500) return new(false, -1);
                Thread.Sleep(10); // Only lock contention is retried; nothing has been published yet.
            }
            try
            {
                if (Native.GetClipboardSequenceNumber() != expected) return new(false, -1, true);
                if (clock.ElapsedMilliseconds >= 500 || !EmptyClipboard()) return new(false, -1);
                for (int i = 0; i < formats.Length; i++)
                {
                    if (SetClipboardData(formats[i].Format, handles[i]) == 0)
                    {
                        // An incomplete text offer could synthesize formats at CloseClipboard.
                        // Leave an owned empty generation for the existing conditional restore.
                        EmptyClipboard();
                        return new(false, Native.GetClipboardSequenceNumber());
                    }
                    handles[i] = 0; // Windows owns each successfully published HGLOBAL.
                }
                return new(true, Native.GetClipboardSequenceNumber());
            }
            finally { CloseClipboard(); }
        }
        finally
        {
            foreach (nint handle in handles) if (handle != 0) GlobalFree(handle);
        }
    }
}
