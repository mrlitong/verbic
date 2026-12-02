using System.IO;

namespace Verbic;

// The buffer lock never spans a device call or a callback. Sealing can therefore
// retain the captured PCM even while native start/stop/disposal is stuck.
internal sealed class AudioSampleBuffer(bool recordAudio = true) : IDisposable
{
    readonly object gate = new();
    readonly MemoryStream recording = new();
    readonly byte[] pending = new byte[3200];
    int used;
    bool sealedAudio;
    byte[]? snapshot;
    public event Action<byte[]>? Frame;
    public long Length { get { lock (gate) return snapshot?.Length ?? recording.Length + used; } }
    public float Append(ReadOnlySpan<float> samples)
    {
        float sum = 0;
        List<byte[]> frames = [];
        lock (gate)
        {
            if (sealedAudio) return 0;
            foreach (float sample in samples)
            {
                float value = Math.Clamp(sample, -1, 1); sum += value * value;
                if (!recordAudio) continue;
                short pcm = (short)Math.Round(value * (value < 0 ? 32768 : 32767));
                pending[used++] = (byte)pcm; pending[used++] = (byte)(pcm >> 8);
                if (used == pending.Length) frames.Add(FlushCore());
            }
        }
        foreach (var frame in frames) Frame?.Invoke(frame);
        return samples.Length == 0 ? 0 : MathF.Sqrt(sum / samples.Length);
    }
    byte[] FlushCore()
    {
        byte[] frame = pending.AsSpan(0, used).ToArray(); recording.Write(frame); used = 0;
        return frame;
    }
    public void Flush()
    {
        byte[]? frame;
        lock (gate) frame = !sealedAudio && used > 0 ? FlushCore() : null;
        if (frame is not null) Frame?.Invoke(frame);
    }
    public byte[] Snapshot()
    {
        byte[]? frame; byte[] result;
        lock (gate)
        {
            if (snapshot is not null) return snapshot;
            frame = used > 0 ? FlushCore() : null;
            result = recording.ToArray();
        }
        if (frame is not null) Frame?.Invoke(frame);
        return result;
    }
    public byte[] Seal()
    {
        lock (gate)
        {
            sealedAudio = true;
            if (snapshot is not null) return snapshot;
            if (used > 0) FlushCore();
            return snapshot = recording.ToArray();
        }
    }
    public void Dispose()
    {
        lock (gate) { sealedAudio = true; recording.Dispose(); }
    }
}
