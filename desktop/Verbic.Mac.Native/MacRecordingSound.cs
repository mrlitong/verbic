using System.Runtime.InteropServices;

namespace Verbic;

internal static partial class MacRecordingSound
{
    public static unsafe bool Play(RecordingSound sound)
    {
        byte[] wave = RecordingSoundWave.Get(sound);
        fixed (byte* data = wave) return verbic_recording_sound_play(data, wave.Length) != 0;
    }

    public static unsafe IRecordingSoundPlayback? Start(uint device, byte[] wave)
    {
        fixed (byte* data = wave)
        {
            nint handle = verbic_endpoint_sound_start(device, data, wave.Length);
            return handle == 0 ? null : new Playback(handle);
        }
    }

    sealed class Playback(nint handle) : IRecordingSoundPlayback
    {
        public bool Finished => verbic_endpoint_sound_finished(handle) != 0;
        public void Dispose() => verbic_endpoint_sound_stop(handle);
    }

    [LibraryImport(MacNative.Library)]
    private static unsafe partial nint verbic_endpoint_sound_start(uint device, byte* wave, int length);
    [LibraryImport(MacNative.Library)]
    private static partial int verbic_endpoint_sound_finished(nint handle);
    [LibraryImport(MacNative.Library)]
    private static partial void verbic_endpoint_sound_stop(nint handle);
    [LibraryImport(MacNative.Library)]
    private static unsafe partial int verbic_recording_sound_play(byte* wave, int length);
}
