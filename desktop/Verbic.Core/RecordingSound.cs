using System.IO;
using System.Runtime.InteropServices;

namespace Verbic;

internal enum RecordingSound { Ready, Ended }

internal static class RecordingSoundWave
{
    // WinMM keeps reading after PlaySound returns. Both small WAVs stay pinned and rooted.
    static readonly byte[] ready = Load("Ready"), ended = Load("Ended");
    public static byte[] Get(RecordingSound sound) => sound == RecordingSound.Ready ? ready : ended;

    // Scale the original PCM, limiting gain by the actual waveform peak, before quantization.
    public static byte[] Compensate(RecordingSound sound, float attenuationDb)
    {
        var wave = Get(sound);
        if (!(attenuationDb > 0)) return wave;
        var result = (byte[])wave.Clone();
        var samples = MemoryMarshal.Cast<byte, short>(result.AsSpan(44));
        int peak = 0;
        foreach (short sample in samples) peak = Math.Max(peak, Math.Abs((int)sample));
        double gain = Math.Min(Math.Pow(10, attenuationDb / 20), (double)short.MaxValue / peak);
        for (int i = 0; i < samples.Length; i++) samples[i] = (short)Math.Round(samples[i] * gain);
        return result;
    }

    static byte[] Load(string name)
    {
        using var stream = typeof(RecordingSoundWave).Assembly.GetManifestResourceStream($"Verbic.{name}.wav")!;
        var bytes = GC.AllocateArray<byte>(checked((int)stream.Length), pinned: true);
        stream.ReadExactly(bytes);
        return bytes;
    }
}

// Order playback requests across fast consecutive dictations. Only the output worker waits
// for the previous native play call to return. Capture, release and recognition never do.
internal sealed class RecordingSoundQueue(Func<RecordingSound, bool> play)
{
    readonly object gate = new();
    Task tail = Task.CompletedTask;

    public Task<bool> Enqueue(RecordingSound sound, Task<AudioDucking?> output, CancellationToken stop, Task<bool>? start = null)
    {
        lock (gate)
        {
            var next = tail.ContinueWith(async _ =>
            {
                if (start is not null && !(start.IsCompletedSuccessfully && start.Result)) return false;
                var lease = await output.ConfigureAwait(false);
                return lease?.Play(sound, stop) ?? play(sound);
            }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default).Unwrap();
            tail = next;
            return next;
        }
    }
}
