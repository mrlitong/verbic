using System.IO;
using System.Net.WebSockets;
using System.Text.Json;

namespace Verbic;

internal enum StandbyState { Unconfigured, Connecting, Available, Failed, Configured }

// Owns only the idle transport. Taking it transfers both socket and pending read.
internal sealed class RecognitionStandby(
    Func<ClientWebSocket, string, CancellationToken, Task>? connect = null,
    Func<ClientWebSocket, CancellationToken, Task<JsonDocument>>? read = null) : IDisposable
{
    sealed class Candidate
    {
        internal readonly ClientWebSocket Socket = new();
        internal Task<JsonDocument>? Response;
        internal Task? Preparing;
        internal bool Taken;
    }
    Candidate? current;
    string? credential;
    readonly CancellationTokenSource lifetime = new();
    bool disposed;
    public StandbyState State { get; private set; } = StandbyState.Unconfigured;
    public event Action? Changed;
    internal Action<DiagnosticEvent>? Diagnostic { get; set; }
    void SetState(StandbyState value)
    {
        if (State == value) return;
        State = value;
        Changed?.Invoke();
    }

    public Task EnsureAsync(string? key)
    {
        if (disposed) return Task.CompletedTask;
        if (credential == key && current is { } active
            && (active.Preparing is { IsCompleted: false } || State == StandbyState.Available))
            return active.Preparing ?? Task.CompletedTask;
        Drop(); credential = key;
        if (string.IsNullOrWhiteSpace(key)) { SetState(StandbyState.Unconfigured); return Task.CompletedTask; }
        var candidate = new Candidate(); current = candidate;
        SetState(StandbyState.Connecting);
        return candidate.Preparing = PrepareAsync(candidate, key);
    }
    async Task PrepareAsync(Candidate candidate, string key)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            await (connect ?? DashScopeSession.OpenSocketAsync)(candidate.Socket, key, timeout.Token);
            if (current != candidate) return;
            candidate.Response = (read ?? DashScopeSession.ReadAsync)(candidate.Socket, lifetime.Token);
            SetState(StandbyState.Available);
            _ = WatchAsync(candidate);
        }
        catch (Exception error) when (error is WebSocketException or OperationCanceledException or ObjectDisposedException or IOException)
        {
            if (current == candidate) { Diagnostic?.Invoke(DiagnosticEvent.FailureEvent(DiagnosticArea.Connection, error)); Drop(); SetState(StandbyState.Failed); }
        }
    }
    async Task WatchAsync(Candidate candidate)
    {
        try { await candidate.Response!; }
        catch (Exception error) when (error is WebSocketException or OperationCanceledException or ObjectDisposedException or IOException or JsonException) { }
        if (candidate.Taken) return; // Recognition now observes and owns the response.
        if (current == candidate) { Drop(); SetState(StandbyState.Failed); }
        if (candidate.Response is { IsCompletedSuccessfully: true }) candidate.Response.Result.Dispose();
    }
    public bool TryTake(string key, DashScopeSession session)
    {
        if (credential != key || State != StandbyState.Available || current is not { Response.IsCompleted: false } candidate) return false;
        candidate.Taken = true;
        session.UsePreparedSocket(candidate.Socket, candidate.Response);
        current = null;
        SetState(StandbyState.Connecting);
        return true;
    }
    void Drop()
    {
        var old = current; current = null;
        if (old is null) return;
        old.Socket.Abort(); old.Socket.Dispose();
        // WatchAsync owns disposal of an untaken response, including late completion.
    }
    public void Dispose() { disposed = true; Drop(); lifetime.Cancel(); lifetime.Dispose(); }
}
