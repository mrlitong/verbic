using Verbic;

internal static partial class Program
{
    sealed class FakeOutputVolume(float initial) : IOutputVolume
    {
        float current = initial;
        bool watching;
        internal float Current
        {
            get => current;
            set { current = value; if (watching) HasChanged = true; }
        }
        public float Decibels => 20 * MathF.Log10(current);
        internal Func<byte[], IRecordingSoundPlayback?>? PlayClip;
        public IRecordingSoundPlayback? Play(byte[] wave) => PlayClip?.Invoke(wave);
        internal int Disposals;
        internal bool Quantize, FailReadAfterWrite, FailWriteAfterChange, FailRestore, FailRelease;
        public float Volume
        {
            get
            {
                if (FailReadAfterWrite && Current != initial) { FailReadAfterWrite = false; throw new OutputVolumeException(); }
                return Current;
            }
            set
            {
                if (FailRestore && value == initial) throw new OutputVolumeException();
                current = Quantize ? MathF.Round(value * 10) / 10 : value;
                if (FailWriteAfterChange) { FailWriteAfterChange = false; throw new OutputVolumeException(); }
            }
        }
        public bool HasChanged { get; private set; }
        public void WatchChanges() { watching = true; HasChanged = false; }
        internal Exception? ReleaseError;
        public void Dispose() { Disposals++; if (ReleaseError is not null) throw ReleaseError; if (FailRelease) throw new OutputVolumeException(); }
    }

    static async Task AudioDuckingChecks()
    {
        var output = new FakeOutputVolume(.8f);
        var lease = AudioDucking.Start(output);
        Check(output.Current == .2f, "other playback is reduced to one quarter without muting");
        lease.Dispose(); lease.Dispose();
        Check(output.Current == .8f && output.Disposals == 1, "temporary volume restores once and releases its endpoint");
        output = new(.8f); lease = AudioDucking.Start(output); output.Current = .6f; lease.Dispose();
        Check(output.Current == .6f, "a manual volume adjustment is preserved at completion");
        output = new(.8f); lease = AudioDucking.Start(output);
        output.Current = .3f; output.Current = .2f; lease.Dispose();
        Check(output.Current == .2f && output.Disposals == 1,
            "manual adjustments returning to the ducked value are still preserved");
        output = new(.7f) { Quantize = true }; lease = AudioDucking.Start(output); lease.Dispose();
        Check(output.Current == .7f, "hardware quantization uses the actual readback to recognize our change");
        output = new(.1f) { Quantize = true }; lease = AudioDucking.Start(output);
        Check(output.Current == .1f, "a low hardware step is preserved instead of rounding playback to silence"); lease.Dispose();
        output = new(.8f) { FailWriteAfterChange = true };
        try { AudioDucking.Start(output); throw new Exception("Expected output failure"); }
        catch (OutputVolumeException) { }
        Check(output.Current == .8f && output.Disposals == 1, "a write that changed volume before failing is rolled back and released");
        output = new(.8f) { FailReadAfterWrite = true };
        try { AudioDucking.Start(output); throw new Exception("Expected output readback failure"); }
        catch (OutputVolumeException) { }
        Check(output.Current == .8f && output.Disposals == 1, "failed volume readback rolls back the temporary change");
        output = new(.8f) { FailReadAfterWrite = true, FailRestore = true };
        try { AudioDucking.Start(output); throw new Exception("Expected rollback failure"); }
        catch (OutputVolumeException error) { Check(error.RestoreFailed, "a failed startup rollback is classified as restore failure"); }
        Check(output.Current == .2f && output.Disposals == 1, "failed startup rollback releases the endpoint without claiming volume was restored");

        using (var f = new Fixture())
        {
            await f.Controller.ToggleAsync(); await f.Controller.CancelAsync();
            Check(f.Host.OutputOpens == 0 && f.Host.Output.Current == .8f, "the default-off setting never opens output volume control");
        }
        foreach (bool streaming in new[] { false, true })
        using (var f = new Fixture())
        {
            f.Host.LowerOtherAudio = true; f.Host.StreamingOutput = streaming; f.Host.Polish = false;
            var result = Gate<string>(); var session = f.Host.QueueSession();
            session.RunOverride = (_, token) => result.Task.WaitAsync(token);
            await f.Controller.ToggleAsync(); await Until(() => f.Host.Output.Current == .2f);
            f.Host.Microphones.Single().Emit([1, 2]); await f.Controller.StopAsync();
            Check(f.Host.Output.Current == .2f, $"{streaming}: stopped microphone keeps other audio low while the result is pending");
            result.SetResult("recognized"); await f.Controller.Completion;
            Check(f.Controller.IsIdle && f.Host.Output.Current == .8f && f.Host.Output.Disposals == 1,
                $"{streaming}: successful transcription restores audio before returning idle");
        }
        using (var f = new Fixture())
        {
            f.Host.LowerOtherAudio = true;
            var correction = Gate<CorrectionResult>(); f.Host.CorrectOverride = (_, _, _) => correction.Task;
            await f.Controller.ToggleAsync(); f.Host.Microphones.Single().Emit([1, 2]);
            await f.Controller.StopAsync(); await Until(() => f.Host.Corrections.Count == 1 && f.Host.Output.Current == .2f);
            Check(f.Host.Output.Current == .2f, "audio stays low throughout natural-language correction");
            correction.SetResult(new("corrected", CorrectionOutcome.Success)); await f.Controller.Completion;
            Check(f.Host.Output.Current == .8f, "correction completion releases temporary playback volume");
        }
        foreach (string outcome in new[] { "candidate", "missing-key", "microphone", "connection", "cancel" })
        using (var f = new Fixture())
        {
            f.Host.LowerOtherAudio = true;
            if (outcome == "missing-key") f.Host.Key = null;
            if (outcome == "microphone") f.Host.OpenError = new IOException("device unavailable");
            if (outcome == "connection")
            {
                f.Host.StreamingOutput = true; var connection = Gate<bool>();
                connection.SetException(new IOException("offline")); f.Host.QueueSession().ConnectGate = connection;
            }
            if (outcome == "candidate")
            { var press = Press(); await f.Controller.ActivateAsync(press); await f.Controller.ActivateAsync(Reject(press)); }
            else { await f.Controller.ToggleAsync(); if (!f.Controller.IsIdle) await f.Controller.CancelAsync(); }
            Check(f.Controller.IsIdle && f.Host.Output.Current == .8f && f.Host.Output.Disposals == 1,
                outcome + ": termination restores the output endpoint and returns idle");
        }
        using (var f = new Fixture())
        {
            f.Host.LowerOtherAudio = true;
            var delayed = Gate<IDisposable?>(); f.Host.AudioStartupOverride = () => delayed.Task;
            var press = Press(); await f.Controller.ActivateAsync(press);
            Check(f.Host.Microphones.Count == 1 && f.Host.Trace.Contains("microphone-start"), "a delayed output endpoint does not delay microphone startup");
            Task cancelling = f.Controller.ActivateAsync(Reject(press));
            Check(!cancelling.IsCompleted && !f.Controller.IsIdle, "cancellation retains ownership while output opening is pending");
            Task cancellingAgain = f.Controller.CancelAsync();
            Check(!cancellingAgain.IsCompleted, "a repeated cancellation waits for the existing cleanup");
            await f.Controller.ToggleAsync();
            Check(f.Host.Microphones.Count == 1, "a new recording cannot start before the previous audio change is restored");
            f.Host.AudioStartupOverride = null;
            delayed.SetResult(AudioDucking.Start(f.Host.Output)); await Task.WhenAll(cancelling, cancellingAgain);
            await Until(() => f.Host.Output.Current == .2f);
            Check(f.Host.Microphones.Count == 2 && f.Host.Results.Count == 0, "late output release permits exactly the queued recording");
            await f.Controller.CancelAsync();
            Check(f.Host.Output.Current == .8f, "the queued recording restores the original volume rather than the old ducked value");
        }
        foreach (bool confirmed in new[] { false, true })
        using (var f = new Fixture())
        {
            f.Host.LowerOtherAudio = true;
            f.Host.Output.FailReadAfterWrite = f.Host.Output.FailRestore = true;
            var press = Press(); await f.Controller.ActivateAsync(press);
            if (confirmed)
            {
                await f.Controller.ActivateAsync(Confirm(press));
                f.Host.Microphones.Single().Emit([1, 2]);
                await f.Controller.StopAsync(); await f.Controller.Completion;
            }
            else await f.Controller.ActivateAsync(Reject(press));
            Check(f.Controller.IsIdle && f.Host.Output.Current == .2f && f.Host.Output.Disposals == 1
                && f.Host.Results.Count == 0 && f.Host.Notices.Single() == L10n.Get("AudioDucking.RestoreFailed"),
                confirmed + ": startup rollback failure reports manual recovery through the appropriate warning channel");
        }
        using (var f = new Fixture())
        {
            f.Host.LowerOtherAudio = true;
            f.Host.AudioStartupOverride = () => Task.FromException<IDisposable?>(new OutputVolumeException());
            await f.Controller.ToggleAsync(); f.Host.Microphones.Single().Emit([1, 2]);
            await f.Controller.StopAsync(); await f.Controller.Completion;
            Check(f.Controller.IsIdle && f.Host.Insertions.Single().Text == "recognized"
                && f.Host.Results.Count == 0 && f.Host.Notices.Single().Contains(L10n.Get("AudioDucking.Unavailable")),
                "unsupported output volume leaves transcription and delivery usable and reports the audio warning");
        }
        using (var f = new Fixture())
        {
            f.Host.LowerOtherAudio = true;
            f.Host.QueueSession().RunOverride = (_, _) => Task.FromException<string>(new IOException("recognition failed"));
            await f.Controller.ToggleAsync(); f.Host.Microphones.Single().Emit([1, 2]);
            await f.Controller.StopAsync(); await f.Controller.Completion;
            Check(f.Host.Output.Current == .8f && f.Host.OutputOpens == 1, "recognition failure restores playback while preserving retry audio");
            await f.Controller.RetryLastAsync(); await f.Controller.Completion;
            Check(f.Host.OutputOpens == 1 && f.Host.Output.Current == .8f,
                "retrying saved audio does not reopen or lower a playback endpoint");
        }
        foreach (bool confirmed in new[] { false, true })
        using (var f = new Fixture())
        {
            f.Host.LowerOtherAudio = true; var press = Press(); await f.Controller.ActivateAsync(press);
            if (confirmed) await f.Controller.ActivateAsync(Confirm(press));
            await Until(() => f.Host.Output.Current == .2f); f.Host.Output.FailRestore = true;
            await f.Controller.CancelAsync();
            Check(f.Controller.IsIdle && f.Host.Output.Disposals == 1
                && (confirmed ? f.Host.Results.Single().Message.Contains(L10n.Get("AudioDucking.RestoreFailed"))
                    : f.Host.Results.Count == 0 && f.Host.Notices.Single() == L10n.Get("AudioDucking.RestoreFailed")),
                confirmed + ": restore failure releases the resource and uses the appropriate existing warning channel");
        }
    }
}
