using System.Diagnostics;

namespace Verbic;

// Volume reads and compensated playback refer to this same bound output device.
internal interface IOutputVolume : IDisposable
{
    float Volume { get; set; }
    float Decibels { get; }
    IRecordingSoundPlayback? Play(byte[] wave);
    void WatchChanges();
    bool HasChanged { get; }
}

// Disposing a playing clip stops it and discards pending samples.
internal interface IRecordingSoundPlayback : IDisposable
{
    bool Finished { get; }
}

internal sealed class OutputVolumeException(int nativeCode = 0, Exception? inner = null, bool restoreFailed = false)
    : Exception(L10n.Get(restoreFailed ? "AudioDucking.RestoreFailed" : "AudioDucking.Unavailable"), inner)
{
    public int NativeCode { get; } = nativeCode;
    public bool RestoreFailed { get; } = restoreFailed;
}

// Own only our temporary change. Hardware can quantize the requested level, so compare
// against its readback; a different current value belongs to the user and is left alone.
internal sealed class AudioDucking : IDisposable
{
    IOutputVolume? output;
    readonly float original, applied, originalDb;
    readonly object playbackGate = new();
    readonly CancellationTokenSource restoring = new();
    internal static readonly TimeSpan PlaybackBudget = TimeSpan.FromMilliseconds(690);

    AudioDucking(IOutputVolume output, float original, float applied, float originalDb)
    { this.output = output; this.original = original; this.applied = applied; this.originalDb = originalDb; }

    public static Task<IDisposable?> StartAsync(Func<IOutputVolume> open)
        => Task.Run<IDisposable?>(() => Start(open()));

    internal static AudioDucking Start(IOutputVolume output)
    {
        float original;
        float originalDb;
        try { original = output.Volume; originalDb = output.Decibels; }
        catch { output.Dispose(); throw; }
        try
        {
            output.Volume = original * .25f;
            float applied = output.Volume;
            // A discrete hardware control may round a very quiet level to silence.
            if (original > 0 && applied == 0) { output.Volume = original; applied = output.Volume; }
            output.WatchChanges();
            return new(output, original, applied, originalDb);
        }
        catch
        {
            try { output.Volume = original; }
            catch (OutputVolumeException error) { throw new OutputVolumeException(error.NativeCode, error, restoreFailed: true); }
            finally { output.Dispose(); }
            throw;
        }
    }

    // Null means the lease already restored the endpoint: use the ordinary, unamplified cue.
    public bool? Play(RecordingSound sound, CancellationToken stop)
    {
        lock (playbackGate)
        {
            if (output is null) return null;
            using var interrupted = CancellationTokenSource.CreateLinkedTokenSource(stop, restoring.Token);
            byte[] wave = RecordingSoundWave.Compensate(sound, originalDb - output.Decibels);
            using var clip = output.Play(wave);
            if (clip is null) return false;
            long started = Stopwatch.GetTimestamp();
            while (!clip.Finished && Stopwatch.GetElapsedTime(started) < PlaybackBudget
                && !interrupted.Token.WaitHandle.WaitOne(5)) { }
            return true;
        }
    }

    public void Dispose()
    {
        restoring.Cancel();
        lock (playbackGate)
        {
            var owned = output;
            if (owned is null) return;
            output = null;
            try { if (!owned.HasChanged && Math.Abs(owned.Volume - applied) < .0001f) owned.Volume = original; }
            finally { owned.Dispose(); }
        }
    }
}
