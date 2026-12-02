using System.Diagnostics;
using Verbic;

internal static partial class Program
{
    static ShortcutActivation Press(long id = 1) => new(id, ShortcutActivationKind.Pressed, Stopwatch.GetTimestamp(), Stopwatch.GetTimestamp());
    static ShortcutActivation Confirm(ShortcutActivation press) => press with { Kind = ShortcutActivationKind.Confirmed, At = Stopwatch.GetTimestamp() };
    static ShortcutActivation Reject(ShortcutActivation press) => press with { Kind = ShortcutActivationKind.Cancelled, At = Stopwatch.GetTimestamp() };

    static async Task EarlyCaptureChecks()
    {
        using (var f = new Fixture())
        {
            var press = Press();
            await f.Controller.ActivateAsync(press);
            f.Host.Microphones.Single().Emit([1, 2]);
            await Task.Yield();
            Check(f.Host.KeyReads == 0 && f.History.Entries.Count == 0 && !f.Host.OverlayVisible
                && f.Host.Results.Count == 0 && f.Host.Sessions.Count == 0 && f.Host.Summaries.Count == 0,
                "candidate opens without credentials, UI, history, upload or diagnostics");
            await f.Controller.ActivateAsync(Reject(press));
            Check(f.Controller.IsIdle && f.Host.Microphones.Single().Disposals == 1
                && f.Host.Summaries.Count == 0 && f.History.Entries.Count == 0,
                "unrelated key silently discards candidate and releases microphone");
        }
        using (var f = new Fixture())
        {
            f.Host.KeyError = new IOException("credential store unavailable");
            await f.Controller.ActivateAsync(Confirm(Press()));
            Check(f.Controller.IsIdle && f.Host.Microphones.Single().Disposals == 1 && f.Host.KeyReads == 1
                && f.Host.Results.Count == 1, "credential read failure releases early capture and reports once without rereading credentials");
        }
        var clock = new MicrophoneClock();
        using (var f = new Fixture(clock))
        {
            var press = Press(); await f.Controller.ActivateAsync(press);
            f.Host.Microphones.Single().EmitLevel(.1f); await Task.Yield();
            clock.Elapsed = TimeSpan.FromSeconds(4);
            await f.Controller.ActivateAsync(Confirm(press));
            Check(!f.Controller.CheckMicrophone() && !f.Host.MicrophoneWarning,
                "sound already captured before confirmation satisfies the existing no-sound check");
            await f.Controller.CancelAsync();
        }
        foreach (bool streaming in new[] { false, true })
        using (var f = new Fixture())
        {
            f.Host.StreamingOutput = streaming;
            var press = Press();
            await f.Controller.ActivateAsync(press);
            var mic = f.Host.Microphones.Single();
            mic.Emit([1, 2]); mic.Emit([3, 4]);
            await f.Controller.ActivateAsync(Confirm(press));
            mic.Emit([5, 6]);
            await f.Controller.StopAsync(); await f.Controller.Completion;
            Check(f.Host.Microphones.Count == 1 && f.Host.Sessions.Single().Audio.SequenceEqual(new byte[] { 1, 2, 3, 4, 5, 6 }),
                $"{streaming}: confirmation keeps the same microphone and prefix exactly once in order");
            var summary = f.Host.Summaries.Single();
            Check(summary.PressToConfirmationMs >= 0 && summary.PressToFirstAudioMs >= 0,
                $"{streaming}: confirmed capture records both numeric press timings");
        }
        foreach (bool confirm in new[] { false, true })
        using (var f = new Fixture())
        {
            f.Host.OpenError = new IOException("device unavailable");
            var press = Press(); await f.Controller.ActivateAsync(press);
            await Until(() => f.Host.Microphones.Single().Disposals == 1);
            Check(f.Host.Results.Count == 0 && f.Host.Summaries.Count == 0, $"{confirm}: early open failure stays silent");
            await f.Controller.ActivateAsync(confirm ? Confirm(press) : Reject(press));
            Check(f.Controller.IsIdle && f.Host.Microphones.Single().Disposals == 1
                && f.Host.Results.Count == (confirm ? 1 : 0) && f.Host.Summaries.Count == (confirm ? 1 : 0),
                $"{confirm}: early failure is reported only on confirmation and never double-disposed");
            Check(f.History.Entries.Count == 0, "early microphone opening failure leaves no history");
        }
        using (var f = new Fixture())
        {
            f.Host.OpenGate = Gate<bool>();
            var press = Press(); await f.Controller.ActivateAsync(press);
            await f.Host.OpenEntered.Task;
            var cancel = f.Controller.ActivateAsync(Reject(press));
            Check(!cancel.IsCompleted && !f.Controller.IsIdle && f.Host.KeyReads == 0,
                "cancel during native open retains ownership until open returns without blocking dispatcher");
            f.Host.OpenGate.SetResult(true); await cancel;
            Check(f.Controller.IsIdle && f.Host.Microphones.Single().Disposals == 1 && f.Host.Summaries.Count == 0,
                "cancelled native open is disposed on completion without diagnostics");
        }
        using (var f = new Fixture())
        {
            f.Host.StreamingOutput = true; f.Host.OpenGate = Gate<bool>();
            var press = Press(); await f.Controller.ActivateAsync(press); await f.Host.OpenEntered.Task;
            await f.Controller.ActivateAsync(Confirm(press));
            Check(f.Host.Sessions.Count == 1 && f.History.Entries.Count == 1 && f.Host.KeyReads == 1
                && !f.Host.OverlayVisible && f.Host.OpenRequested,
                "immediate release confirms and starts recognition while device opening is still pending");
            var stop = f.Controller.ActivateAsync(Confirm(Press(2)));
            Check(!stop.IsCompleted, "a second confirmed toggle during open waits for the same capture to stop");
            f.Host.OpenGate.SetResult(true); await stop; await f.Controller.Completion;
            Check(f.Controller.IsIdle && f.Host.Microphones.Single().Stops == 1,
                "stop requested during opening is retained and releases the same device");
        }
        using (var f = new Fixture())
        {
            f.Host.StreamingOutput = true; f.Host.OpenGate = Gate<bool>();
            f.Host.OpenError = new IOException("device disappeared during opening");
            var press = Press(); await f.Controller.ActivateAsync(press); await f.Host.OpenEntered.Task;
            await f.Controller.ActivateAsync(Confirm(press));
            f.Host.OpenGate.SetResult(true); await Until(() => f.Controller.IsIdle);
            Check(f.Host.Results.Count == 1 && f.Host.Microphones.Single().Disposals == 1 && f.Host.Summaries.Count == 1,
                "asynchronous open failure after confirmation cancels recognition and reports once");
            Check(f.History.Entries.Count == 0, "asynchronous microphone opening failure removes the pending history entry");
        }
        using (var f = new Fixture())
        {
            f.Host.StreamingOutput = true;
            var press = Press(); await f.Controller.ActivateAsync(press);
            var mic = f.Host.Microphones.Single();
            for (int i = 0; i < 301; i++) mic.Emit([1, 2]);
            await f.Controller.ActivateAsync(Confirm(press));
            mic.Emit([3, 4]); await f.Controller.StopAsync(); await f.Controller.Completion;
            Check(f.Host.Sessions.Single().Audio.Count == 604 && f.Host.Sessions.Single().Audio.TakeLast(2).SequenceEqual(new byte[] { 3, 4 }),
                "a held modifier's prefix is not truncated by the subsequent bounded upload queue");
        }
        using (var f = new Fixture())
        {
            f.Host.CanPreOpenMicrophone = false;
            var press = Press(); await f.Controller.ActivateAsync(press);
            Check(f.Host.Microphones.Count == 0 && f.Host.KeyReads == 0,
                "undecided microphone permission does not open or prompt before confirmation");
            await f.Controller.ActivateAsync(Confirm(press));
            Check(f.Host.Microphones.Count == 1 && f.Controller.Phase == DictationPhase.Recording,
                "permission exception opens through the normal path after confirmation");
            await f.Controller.CancelAsync();
            Check(f.Host.Summaries.Single().PressToFirstAudioMs is null,
                "no received audio is recorded as absent rather than zero latency");
        }
        using (var f = new Fixture())
        {
            await f.Controller.ToggleAsync(); f.Host.Microphones.Single().Emit([8, 9]);
            await f.Controller.StopAsync(); await f.Controller.Completion;
            var press = Press(); await f.Controller.ActivateAsync(press);
            await f.Controller.ActivateAsync(Reject(press));
            Check(f.Controller.CanShowLastResult && f.Host.Summaries.Count == 1 && f.History.Entries.Count == 1,
                "cancelled candidate preserves the previous result and history");
        }
    }
}
