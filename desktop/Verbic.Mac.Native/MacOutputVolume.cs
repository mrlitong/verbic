using System.Runtime.InteropServices;

namespace Verbic;

internal sealed partial class MacOutputVolume(uint device) : IOutputVolume
{
    nint observation;

    public static IOutputVolume Open()
    {
        Check(verbic_output_volume_open(out uint device));
        return new MacOutputVolume(device);
    }

    public float Volume
    {
        get { Check(verbic_output_volume_read(device, out float value)); return value; }
        set => Check(verbic_output_volume_write(device, value));
    }

    public float Decibels => verbic_output_volume_db(device);
    public IRecordingSoundPlayback? Play(byte[] wave) => MacRecordingSound.Start(device, wave);

    public void WatchChanges() => Check(verbic_output_volume_watch(device, out observation));
    public bool HasChanged => verbic_output_volume_changed(observation) != 0;

    public void Dispose()
    {
        if (observation == 0) return;
        verbic_output_volume_unwatch(observation);
        observation = 0;
    }

    static void Check(int status) { if (status != 0) throw new OutputVolumeException(status); }

    [LibraryImport(MacNative.Library)]
    private static partial float verbic_output_volume_db(uint device);
    [LibraryImport(MacNative.Library)]
    private static partial int verbic_output_volume_open(out uint device);
    [LibraryImport(MacNative.Library)]
    private static partial int verbic_output_volume_read(uint device, out float volume);
    [LibraryImport(MacNative.Library)]
    private static partial int verbic_output_volume_write(uint device, float volume);
    [LibraryImport(MacNative.Library)]
    private static partial int verbic_output_volume_watch(uint device, out nint observation);
    [LibraryImport(MacNative.Library)]
    private static partial int verbic_output_volume_changed(nint observation);
    [LibraryImport(MacNative.Library)]
    private static partial void verbic_output_volume_unwatch(nint observation);
}
