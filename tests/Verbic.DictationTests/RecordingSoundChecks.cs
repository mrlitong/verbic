using System.Collections.Concurrent;
using Verbic;

internal static partial class Program
{
    sealed class TestClip(Func<float> volume) : IRecordingSoundPlayback
    {
        public volatile bool Done;
        public bool Finished => Done;
        public float? StoppedAt;
        public void Dispose() => StoppedAt = volume();
    }

    static int Peak(byte[] wave)
    {
        int peak = 0;
        foreach (short sample in System.Runtime.InteropServices.MemoryMarshal.Cast<byte, short>(wave.AsSpan(44)))
            peak = Math.Max(peak, Math.Abs((int)sample));
        return peak;
    }

    static async Task CompensatedSoundChecks()
    {
        foreach (var cue in new[] { RecordingSound.Ready, RecordingSound.Ended })
        {
            var wave = RecordingSoundWave.Get(cue);
            using var reader = new BinaryReader(new MemoryStream(wave));
            Check(reader.ReadUInt32() == 0x46464952 && reader.ReadInt32() == wave.Length - 8 &&
                reader.ReadBytes(8).AsSpan().SequenceEqual("WAVEfmt "u8) && reader.ReadInt32() == 16 &&
                reader.ReadInt16() == 1 && reader.ReadInt16() == 2 && reader.ReadInt32() == 48000 &&
                reader.ReadInt32() == 192000 && reader.ReadInt16() == 4 && reader.ReadInt16() == 16 &&
                reader.ReadBytes(4).AsSpan().SequenceEqual("data"u8) && reader.ReadInt32() == 21120 * 4 &&
                wave.Length == 44 + 21120 * 4, cue + ": stereo PCM, 440 ms and no metadata");
            Check(Peak(wave) == (cue == RecordingSound.Ready ? 1786 : 1739), cue + ": reference playback level");
        }
        var normal = RecordingSoundWave.Get(RecordingSound.Ready);
        Check(ReferenceEquals(normal, RecordingSoundWave.Compensate(RecordingSound.Ready, -6)) &&
            Peak(RecordingSoundWave.Compensate(RecordingSound.Ready, 60)) == short.MaxValue, "gain only boosts, limited by PCM headroom");
        foreach (bool timeout in new[] { false, true })
        using (var f = new Fixture())
        {
            var open = Gate<IDisposable?>();
            f.Host.AudioStartupOverride = () => open.Task;
            f.Host.RecordingSounds = f.Host.LowerOtherAudio = true;
            var output = f.Host.Output;
            var played = new ConcurrentQueue<(int Peak, TestClip Clip)>();
            output.PlayClip = wave =>
            {
                var clip = new TestClip(() => output.Current);
                played.Enqueue((Peak(wave), clip));
                return clip;
            };
            await f.Controller.ToggleAsync();
            var mic = f.Host.Microphones.Single();
            mic.Emit([1, 2]);
            Check(f.Controller.Phase == DictationPhase.Recording && played.IsEmpty && output.Current == .8f,
                "recording proceeds while the cue waits for the ducked device");
            open.SetResult(AudioDucking.Start(output));
            await Until(() => played.Count == 1);
            var ready = played.First();
            Check(ready.Peak == 4 * Peak(normal), "ready sound uses the measured endpoint attenuation");
            if (!timeout) output.Current = .4f;
            Task cancel = f.Controller.CancelAsync();
            await Until(() => played.Count == 2);
            var end = played.Last();
            float applied = timeout ? .2f : .4f;
            Check(ready.Clip.StoppedAt == applied && output.Disposals == 0 &&
                end.Peak == (timeout ? 4 : 2) * Peak(RecordingSoundWave.Get(RecordingSound.Ended)),
                "end replaces ready, reads current volume again and retains the volume lease");
            if (!timeout) end.Clip.Done = true;
            await cancel;
            Check(end.Clip.StoppedAt == applied && output.Current == (timeout ? .8f : .4f),
                timeout ? "missing native completion stops the amplified end cue before restore"
                        : "completed playback releases device and preserves a manual volume change");
        }

        using (var f = new Fixture())
        {
            f.Host.RecordingSounds = f.Host.LowerOtherAudio = true;
            var output = f.Host.Output;
            var ready = new TestClip(() => output.Current) { Done = true };
            var started = Gate<bool>();
            output.PlayClip = _ => { started.SetResult(true); return ready; };
            var lateEnd = Gate<float>();
            f.Host.SoundPlayer = cue => { if (cue == RecordingSound.Ended) lateEnd.SetResult(output.Current); return true; };
            await f.Controller.ToggleAsync();
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var mic = f.Host.Microphones.Single();
            mic.StopGate = Gate<byte[]>();
            Task cancel = f.Controller.CancelAsync();
            await Until(() => output.Disposals == 1);
            mic.StopGate.SetResult([]);
            await cancel;
            Check(await lateEnd.Task.WaitAsync(TimeSpan.FromSeconds(5)) == .8f,
                "a microphone that stops after the restoration deadline plays its paired end cue without gain");
        }
    }

    static async Task RecordingSoundChecks()
    {
        await CompensatedSoundChecks();
        foreach (string outcome in new[] { "stop", "cancel", "disconnect", "stop-error" })
        using (var f = new Fixture())
        {
            var calls = new ConcurrentQueue<RecordingSound>();
            f.Host.RecordingSounds = true;
            f.Host.SoundPlayer = cue => { calls.Enqueue(cue); return true; };
            var press = Press();
            await f.Controller.ActivateAsync(press);
            var mic = f.Host.Microphones.Single();
            Check(calls.IsEmpty && f.Controller.Phase == DictationPhase.Preparing, "preopened candidate is silent");
            await f.Controller.ActivateAsync(Confirm(press));
            await Until(() => calls.Count == 1);
            mic.Emit([1, 2]);
            mic.StopGate = Gate<byte[]>();
            Task finish = Task.CompletedTask;
            if (outcome == "disconnect") mic.Fail("disconnected");
            else finish = outcome == "cancel" ? f.Controller.CancelAsync() : f.Controller.StopAsync();
            await Until(() => mic.Stops == 1);
            Check(calls.SequenceEqual([RecordingSound.Ready]), outcome + ": no end cue until the device closes");
            if (outcome == "stop-error") mic.StopGate.SetException(new IOException("stop failed"));
            else mic.StopGate.SetResult([1, 2]);
            await finish;
            await Until(() => f.Controller.IsIdle && calls.Count >= 2);
            await f.Controller.WaitForAudioReleaseAsync();
            Check(calls.SequenceEqual([RecordingSound.Ready, RecordingSound.Ended]), outcome + ": one paired end cue");
        }

        using (var f = new Fixture())
        {
            // A final successful dictation acts as a fence for all earlier queued play calls.
            var calls = new ConcurrentQueue<RecordingSound>();
            f.Host.SoundPlayer = cue => { calls.Enqueue(cue); return true; };
            await f.Controller.ToggleAsync(); await f.Controller.CancelAsync(); // sounds off
            f.Host.RecordingSounds = true;
            var press = Press();
            await f.Controller.ActivateAsync(press); await f.Controller.ActivateAsync(Reject(press));
            f.Host.OpenError = new IOException("no microphone");
            await f.Controller.ToggleAsync();
            f.Host.OpenError = null;
            using var unblock = new ManualResetEventSlim();
            f.Host.SoundPlayer = cue => { calls.Enqueue(cue); unblock.Wait(); return false; };
            try
            {
                await f.Controller.ToggleAsync().WaitAsync(TimeSpan.FromSeconds(5));
                await Until(() => calls.Count > 0);
                f.Host.Microphones.Last().Emit([1, 2]);
                await f.Controller.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
                await f.Controller.Completion.WaitAsync(TimeSpan.FromSeconds(5));
                Check(f.Host.Insertions.Single().Text == "recognized",
                    "capture and delivery finish while the output driver is still opening");
            }
            finally { unblock.Set(); }
            f.Host.SoundPlayer = cue => { calls.Enqueue(cue); return true; };
            await f.Controller.ToggleAsync(); await f.Controller.CancelAsync();
            await Until(() => calls.Contains(RecordingSound.Ended));
            Check(calls.SequenceEqual([RecordingSound.Ready, RecordingSound.Ready, RecordingSound.Ended]),
                "disabled, rejected and failed microphone attempts are silent, failed start playback has no end cue");
        }
    }
}
