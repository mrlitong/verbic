namespace Verbic;

internal sealed class ShortcutClock : TimeProvider
{
    long ticks = TimeSpan.TicksPerSecond;
    readonly List<ClockTimer> timers = [];
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    public override long GetTimestamp() => ticks;
    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new ClockTimer(this, callback, state); timers.Add(timer); timer.Change(dueTime, period); return timer;
    }
    public void Advance(int milliseconds, bool fire = true)
    {
        ticks += TimeSpan.FromMilliseconds(milliseconds).Ticks;
        if (fire) foreach (var timer in timers.ToArray()) timer.Fire();
    }
    sealed class ClockTimer(ShortcutClock clock, TimerCallback callback, object? state) : ITimer
    {
        long? due;
        public bool Change(TimeSpan dueTime, TimeSpan period)
        { due = dueTime == Timeout.InfiniteTimeSpan ? null : clock.ticks + dueTime.Ticks; return true; }
        public void Fire() { if (due is { } at && clock.ticks >= at) { due = null; callback(state); } }
        public void Dispose() => due = null;
        public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
    }
}
