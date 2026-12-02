using Verbic;

internal static partial class Program
{
    sealed class DeadlineClock : TimeProvider
    {
        TimeSpan elapsed;
        readonly List<ManualTimer> timers = [];
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => elapsed.Ticks;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new ManualTimer(this, callback, state);
            timers.Add(timer); timer.Change(dueTime, period); return timer;
        }
        internal void Advance(TimeSpan time)
        {
            elapsed += time;
            foreach (var timer in timers.ToArray()) timer.Fire();
        }
        sealed class ManualTimer(DeadlineClock clock, TimerCallback callback, object? state) : ITimer
        {
            TimeSpan? due;
            bool disposed;
            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                if (disposed) return false;
                if (period != Timeout.InfiniteTimeSpan && period != TimeSpan.Zero) throw new NotSupportedException();
                due = dueTime == Timeout.InfiniteTimeSpan ? null : clock.elapsed + dueTime;
                return true;
            }
            internal void Fire()
            {
                if (!disposed && due is { } at && clock.elapsed >= at) { due = null; callback(state); }
            }
            public void Dispose() { disposed = true; due = null; }
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
        }
    }

    static void CheckTimeout(Fixture f, Guid id, byte[] audio, string scenario)
    {
        Check(f.Controller.IsIdle && !f.Host.CancelEnabled && !f.Host.OverlayVisible,
            scenario + ": timeout releases busy state, Escape and overlay");
        Check(f.Host.Results is [{ Error: true, Retry: true }]
            && f.Host.Results[0].Message.Contains(L10n.Get("App.ResultTimeout"))
            && f.History.Find(id)!.Status == HistoryStatus.Failed && f.History.ReadAudio(id).SequenceEqual(audio),
            scenario + ": result timeout preserves the complete recording and offers retry");
        Check(f.Host.Insertions.Count == 0 && f.Host.Output.Current == .8f,
            scenario + ": timeout restores playback and cannot deliver success");
    }

    static async Task ResultDeadlineChecks()
    {
        foreach (string stage in new[] { "result-continuation", "final-pump", "pending-pump", "result-wait" })
        {
            var clock = new DeadlineClock();
            using var f = new Fixture(clock);
            f.Host.StreamingOutput = f.Host.LowerOtherAudio = true;
            var result = Gate<string>();
            var pump = Gate<bool>();
            var session = f.Host.QueueSession();
            session.RunOverride = async (_, token) => stage == "result-wait"
                ? await result.Task.WaitAsync(token) : await result.Task;
            if (stage is "final-pump" or "pending-pump")
                f.Host.Stream = new FakeStream { UpdateOverride = async (_, active, _) =>
                {
                    if (stage == "pending-pump") await pump.Task;
                    clock.Advance(TimeSpan.FromSeconds(30));
                    return active(); // Native streaming can return false, without throwing OCE.
                } };
            await f.Controller.ToggleAsync();
            await Until(() => f.Host.Output.Current == .2f);
            byte[] audio = [1, 2, 3, 4];
            f.Host.Microphones.Single().Emit(audio);
            var id = f.History.Entries.Single().Id;
            if (stage == "pending-pump") session.Update("partial");
            await f.Controller.StopAsync();
            if (stage == "result-continuation")
            {
                result.SetResult("recognized");
                // Queue the result continuation, then expire the deadline before it runs.
                clock.Advance(TimeSpan.FromSeconds(30));
            }
            else if (stage == "result-wait") clock.Advance(TimeSpan.FromSeconds(30));
            else { result.SetResult("recognized"); pump.SetResult(true); }
            await f.Controller.Completion;
            CheckTimeout(f, id, audio, stage);
            await f.Controller.RetryLastAsync(); await f.Controller.Completion;
            Check(f.Controller.IsIdle && f.History.Find(id)!.Status == HistoryStatus.Completed
                && f.Host.Microphones.Count == 1, stage + ": the preserved audio can actually be retried");
        }
        foreach (int seconds in new[] { 1, 60, 120 })
        {
            var clock = new DeadlineClock();
            using var f = new Fixture(clock);
            f.Host.StreamingOutput = true;
            byte[] audio = new byte[32000 * seconds];
            var id = f.History.Begin(); f.History.SaveAudio(id, audio); f.History.Fail(id, "", "offline");
            var result = Gate<string>(); var consumed = Gate<bool>();
            var session = f.Host.QueueSession();
            session.RunOverride = async (reader, token) =>
            {
                if (seconds != 120)
                {
                    await foreach (var frame in reader.ReadAllAsync(token)) session.Audio.AddRange(frame);
                    consumed.SetResult(true);
                }
                return await result.Task.WaitAsync(token);
            };
            Task retry = f.Controller.RetryHistoryAsync(id);
            if (seconds == 120) await Until(() => session.Runs == 1);
            else await consumed.Task;
            clock.Advance(TimeSpan.FromSeconds(44));
            Check(!f.Controller.Completion.IsCompleted, seconds + ": retry remains active before 45 seconds");
            clock.Advance(TimeSpan.FromSeconds(1));
            if (seconds == 60)
            {
                Check(!f.Controller.Completion.IsCompleted, "long retry survives the old fixed 45-second deadline");
                result.SetResult("recognized"); await retry; await f.Controller.Completion;
                Check(f.Controller.IsIdle && f.History.Find(id)!.Status == HistoryStatus.Completed
                    && session.Audio.SequenceEqual(audio), "long retry uploads every byte and can complete after 45 seconds");
            }
            else
            {
                if (seconds == 120)
                {
                    clock.Advance(TimeSpan.FromSeconds(104));
                    Check(!retry.IsCompleted, "blocked upload retains its duration plus 30-second result budget");
                    clock.Advance(TimeSpan.FromSeconds(1));
                }
                await retry; await f.Controller.Completion;
                CheckTimeout(f, id, audio, seconds + "-second retry");
            }
        }
        using (var f = new Fixture(new DeadlineClock()))
        {
            f.Host.StreamingOutput = true;
            await f.Controller.ToggleAsync(); f.Host.Microphones.Single().Emit([1, 2]);
            await f.Controller.CancelAsync(); await f.Controller.Completion;
            Check(f.Controller.IsIdle && f.Host.Results.Count == 0 && f.History.Entries.Count == 0,
                "explicit cancellation remains cancellation, not result timeout");
        }
    }
}
