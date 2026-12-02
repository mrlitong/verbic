using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace Verbic;

// A cue fits in a single shared-mode buffer. The endpoint clock measures samples
// actually played, including the initial device latency, independently of the wall clock.
internal sealed class WindowsEndpointSound(AudioClient client, ulong endPosition) : IRecordingSoundPlayback
{
    public static WindowsEndpointSound? Start(MMDevice device, byte[] wave)
    {
        AudioClient? client = null;
        try
        {
            client = device.AudioClient;
            using var stream = new System.IO.MemoryStream(wave, writable: false);
            using var reader = new WaveFileReader(stream);
            var format = reader.WaveFormat;
            int bytes = checked((int)reader.Length), frames = bytes / format.BlockAlign;
            reader.Position = 0;
            int dataOffset = checked((int)stream.Position);
            client.Initialize(AudioClientShareMode.Shared, AudioClientStreamFlags.AutoConvertPcm | AudioClientStreamFlags.SrcDefaultQuality,
                ((long)frames * TimeSpan.TicksPerSecond + format.SampleRate - 1) / format.SampleRate, 0, format, Guid.Empty);
            var renderer = client.AudioRenderClient;
            var buffer = renderer.GetBuffer(frames);
            Marshal.Copy(wave, dataOffset, buffer, bytes);
            renderer.ReleaseBuffer(frames, AudioClientBufferFlags.None);
            ulong end = client.AudioClockClient.Frequency * (ulong)frames / (ulong)format.SampleRate;
            client.Start();
            return new(client, end);
        }
        catch (COMException) { client?.Dispose(); return null; }
    }

    public bool Finished
    {
        get
        {
            try { return client.AudioClockClient.GetPosition(out var position, out _) && position >= endPosition; }
            catch (COMException) { return true; } // Endpoint disappeared during playback.
        }
    }

    public void Dispose()
    {
        try { client.Stop(); client.Reset(); }
        catch (COMException) { /* Invalidated device. Release the stream before restoring volume. */ }
        finally { client.Dispose(); }
    }
}
