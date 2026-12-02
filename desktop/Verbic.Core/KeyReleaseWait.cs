using System.Diagnostics;

namespace Verbic;

internal enum InputDispatch { Sent, Held, Rejected, Partial }

// One cumulative key-release budget per delivery/update, including a key pressed at dispatch.
internal sealed class KeyReleaseWait(Func<int, Task>? delay = null)
{
    readonly Func<int, Task> delay = delay ?? (milliseconds => Task.Delay(milliseconds));
    double remaining = 1000;

    internal async Task<bool> WaitAsync(Func<bool> held, Func<bool> active, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        while (active() && held())
            if (!await PauseAsync(token)) return false;
        return active();
    }

    // A native Held result needs a bounded pause even if the key was released since that check.
    internal async Task<bool> PauseAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (remaining <= 0) return false;
        int milliseconds = (int)Math.Ceiling(Math.Min(50, remaining));
        long started = Stopwatch.GetTimestamp();
        await delay(milliseconds).WaitAsync(token);
        remaining -= Math.Max(milliseconds, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        return true;
    }
}
