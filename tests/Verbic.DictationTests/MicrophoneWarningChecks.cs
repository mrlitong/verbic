using Verbic;

internal static partial class Program
{
    sealed class MicrophoneClock : TimeProvider
    {
        internal TimeSpan Elapsed;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Elapsed.Ticks;
    }

    static async Task MicrophoneWarningChecks()
    {
        var clock = new MicrophoneClock();
        using (var f = new Fixture(clock))
        {
            Check(!f.Controller.CheckMicrophone(), "idle has no microphone check");
            // Delayed recognition must not delay the local warning, even without audio callbacks.
            f.Host.StreamingOutput = true;
            var session = f.Host.QueueSession();
            session.ConnectGate = Gate<bool>();
            Task start = f.Controller.ToggleAsync();
            clock.Elapsed = TimeSpan.FromMilliseconds(2999);
            Check(f.Controller.CheckMicrophone() && !f.Host.MicrophoneWarning,
                "no callbacks: no warning before three seconds");
            clock.Elapsed = TimeSpan.FromSeconds(3);
            Check(!f.Controller.CheckMicrophone() && f.Host.MicrophoneWarning && !start.IsCompleted,
                "no callbacks: warns at three seconds while recognition is connecting");
            f.Controller.CheckMicrophone();
            Check(f.Host.MicrophoneWarnings.SequenceEqual([true]) && f.Controller.Phase == DictationPhase.Recording
                && f.Host.Results.Count == 0 && f.Host.Microphones.Single().Stops == 0,
                "warning is shown once without ending recording or presenting a failure");
            session.ConnectGate.SetResult(true);
            await start;
            var mic = f.Host.Microphones.Single();
            mic.EmitLevel(.005f);
            await Task.Yield();
            Check(f.Host.MicrophoneWarning, "subthreshold levels do not dismiss the warning");
            mic.EmitLevel(.01f);
            await Task.Yield();
            Check(!f.Host.MicrophoneWarning && f.Host.MicrophoneWarnings.SequenceEqual([true, false]),
                "first audible level clears the warning");
            mic.EmitLevel(0);
            await Task.Yield();
            clock.Elapsed = TimeSpan.FromMinutes(2);
            Check(!f.Controller.CheckMicrophone() && !f.Host.MicrophoneWarning,
                "later thinking pauses do not warn again");
            await f.Controller.CancelAsync();
            await f.Controller.Completion;

            // A replacement recording starts its own clock and rejects levels from the old device.
            await f.Controller.ToggleAsync();
            mic.EmitLevel(.5f);
            await Task.Yield();
            clock.Elapsed += TimeSpan.FromMilliseconds(2999);
            Check(f.Controller.CheckMicrophone() && !f.Host.MicrophoneWarning, "replacement starts a fresh three-second budget");
            clock.Elapsed += TimeSpan.FromMilliseconds(1);
            f.Controller.CheckMicrophone();
            Check(f.Host.MicrophoneWarning, "old device callbacks cannot satisfy a replacement's sound check");
            await f.Controller.CancelAsync();
            await f.Controller.Completion;
            mic.EmitLevel(.5f);
            await Task.Yield();
            Check(!f.Host.MicrophoneWarning && !f.Controller.CheckMicrophone(), "cancel removes the warning and ignores stale callbacks");
        }

        clock = new MicrophoneClock();
        using (var f = new Fixture(clock))
        {
            await f.Controller.ToggleAsync();
            f.Host.Microphones.Single().EmitLevel(.02f);
            await Task.Yield();
            clock.Elapsed = TimeSpan.FromMinutes(1);
            Check(!f.Controller.CheckMicrophone() && f.Host.MicrophoneWarnings.Count == 0,
                "audible input without any transcript never raises a microphone warning");
            await f.Controller.CancelAsync();
            await f.Controller.Completion;
        }

        foreach (bool fail in new[] { false, true })
        {
            clock = new MicrophoneClock();
            using var f = new Fixture(clock);
            await f.Controller.ToggleAsync();
            var mic = f.Host.Microphones.Single();
            // Silent callbacks must have the same deadline as a completely missing callback.
            for (int i = 1; i <= 3; i++)
            {
                mic.EmitLevel(0);
                await Task.Yield();
                clock.Elapsed = TimeSpan.FromSeconds(i);
                f.Controller.CheckMicrophone();
            }
            Check(f.Host.MicrophoneWarning, "zero levels warn at the same three-second deadline");
            if (fail)
            {
                mic.Fail("device lost");
                await Until(() => f.Controller.IsIdle);
            }
            else
            {
                mic.StopGate = Gate<byte[]>();
                Task stop = f.Controller.StopAsync();
                Check(!f.Host.MicrophoneWarning && !f.Controller.CheckMicrophone() && !stop.IsCompleted,
                    "finish clears the warning immediately, before audio stop completes");
                mic.StopGate.SetResult([0, 0]);
                await stop;
            }
            await f.Controller.Completion;
            Check(!f.Host.MicrophoneWarning && !f.Controller.CheckMicrophone(),
                fail ? "device failure clears the warning" : "finished recording does not warn again");
        }

        clock = new MicrophoneClock();
        using (var f = new Fixture(clock))
        {
            f.Host.QueueSession().Text = "";
            await f.Controller.ToggleAsync();
            f.Host.Microphones.Single().Emit([0, 0]);
            await f.Controller.StopAsync();
            await f.Controller.Completion;
            var session = f.Host.QueueSession();
            session.ConnectGate = Gate<bool>();
            Task retry = f.Controller.RetryLastAsync();
            clock.Elapsed = TimeSpan.FromMinutes(1);
            Check(!f.Controller.CheckMicrophone() && f.Host.MicrophoneWarnings.Count == 0,
                "replaying saved audio does not check a microphone");
            session.ConnectGate.SetResult(true);
            await retry;
            await f.Controller.Completion;
        }
    }
}
