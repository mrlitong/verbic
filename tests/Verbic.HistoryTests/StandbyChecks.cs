using System.Net.WebSockets;
using System.Text.Json;
using Verbic;

internal static class StandbyChecks
{
    static TaskCompletionSource<T> Gate<T>() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal static async Task RunAsync(Action<bool, string> check)
    {
        var connects = new Queue<TaskCompletionSource<bool>>();
        var reads = new Queue<TaskCompletionSource<JsonDocument>>();
        using var standby = new RecognitionStandby((_, _, _) => connects.Dequeue().Task, (_, _) => reads.Dequeue().Task);
        await standby.EnsureAsync(null);
        check(standby.State == StandbyState.Unconfigured, "empty credential is explicitly unconfigured");
        var old = Gate<bool>(); connects.Enqueue(old);
        Task oldPreparing = standby.EnsureAsync("old-key");
        var current = Gate<bool>(); connects.Enqueue(current);
        Task preparing = standby.EnsureAsync("new-key");
        old.SetException(new WebSocketException()); await oldPreparing;
        check(standby.State == StandbyState.Connecting, "old credential failure cannot overwrite the replacement connection state");
        var response = Gate<JsonDocument>(); reads.Enqueue(response);
        current.SetResult(true); await preparing;
        check(standby.State == StandbyState.Available, "only the current credential establishes available state");
        await using var session = new DashScopeSession("new-key", false);
        check(!standby.TryTake("old-key", session) && standby.TryTake("new-key", session), "standby transfers only to the matching credential");
        var next = Gate<bool>(); connects.Enqueue(next);
        Task nextPreparing = standby.EnsureAsync("new-key");
        response.SetException(new WebSocketException()); await Task.Yield();
        check(standby.State == StandbyState.Connecting, "taken connection failure cannot change its replacement state");
        next.SetException(new WebSocketException()); await nextPreparing;
        check(standby.State == StandbyState.Failed, "current connection failure is visible");
        var restored = Gate<bool>(); connects.Enqueue(restored);
        var closed = Gate<JsonDocument>(); reads.Enqueue(closed);
        Task restoring = standby.EnsureAsync("new-key"); restored.SetResult(true); await restoring;
        closed.SetException(new WebSocketException());
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        while (standby.State != StandbyState.Failed) await Task.Delay(1, timeout.Token);
        check(true, "idle connection loss updates availability without waiting for the timer");
        await standby.EnsureAsync(null);
        check(standby.State == StandbyState.Unconfigured, "credential removal clears old failure state");
    }
}
