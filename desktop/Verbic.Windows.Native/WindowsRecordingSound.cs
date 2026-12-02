using System.Runtime.InteropServices;

namespace Verbic;

internal static class WindowsRecordingSound
{
    const uint Async = 1, NoDefault = 2, Memory = 4;

    public static bool Play(RecordingSound sound)
        => PlaySoundW(Marshal.UnsafeAddrOfPinnedArrayElement(RecordingSoundWave.Get(sound), 0), 0, Async | NoDefault | Memory);

    [DllImport("winmm.dll", ExactSpelling = true)]
    static extern bool PlaySoundW(nint wave, nint module, uint flags);
}
