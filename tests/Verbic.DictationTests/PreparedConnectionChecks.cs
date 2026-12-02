using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Verbic;

internal static partial class Program
{
    sealed class RecognitionSocket : WebSocket
    {
        readonly Channel<byte[]> responses = Channel.CreateUnbounded<byte[]>();
        internal readonly List<byte> Audio = [];
        internal readonly List<string> Actions = [];
        internal Action? Aborted;
        internal Func<CancellationToken, Task>? SendOverride;
        internal int Disposals;
        WebSocketState state = WebSocketState.Open;
        public override WebSocketState State => state;
        public override WebSocketCloseStatus? CloseStatus => null;
        public override string? CloseStatusDescription => null;
        public override string? SubProtocol => null;
        internal void Respond(string json) => responses.Writer.TryWrite(Encoding.UTF8.GetBytes(json));
        public override async Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken token)
        {
            var bytes = await responses.Reader.ReadAsync(token);
            bytes.AsSpan().CopyTo(buffer.AsSpan()); return new(bytes.Length, WebSocketMessageType.Text, true);
        }
        public override async Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType type, bool end, CancellationToken token)
        {
            if (SendOverride is not null) { await SendOverride(token); return; }
            if (type == WebSocketMessageType.Binary) { Audio.AddRange(buffer); return; }
            using var message = JsonDocument.Parse(buffer.AsMemory());
            string action = message.RootElement.GetProperty("header").GetProperty("action").GetString()!;
            Actions.Add(action);
            if (action == "finish-task")
            {
                Respond("""{"header":{"event":"result-generated"},"payload":{"output":{"sentence":{"sentence_id":0,"text":"recognized","sentence_end":true}}}}""");
                Respond("""{"header":{"event":"task-finished"}}""");
            }
        }
        public override void Abort() { state = WebSocketState.Aborted; Aborted?.Invoke(); responses.Writer.TryComplete(new OperationCanceledException("Aborted")); }
        public override void Dispose() { Disposals++; state = WebSocketState.Closed; }
        public override Task CloseAsync(WebSocketCloseStatus status, string? description, CancellationToken token) => Task.CompletedTask;
        public override Task CloseOutputAsync(WebSocketCloseStatus status, string? description, CancellationToken token) => Task.CompletedTask;
    }

    static async Task PreparedConnectionChecks()
    {
        foreach (string failure in new[] { "black-hole", "keepalive-abort", "send-stall", "transport-error", "stop-during-reconnect", "cancel-during-reconnect" })
        {
            var clock = new DeadlineClock();
            using var f = new Fixture(); f.Host.StreamingOutput = true;
            var first = Gate<JsonDocument>(); var freshReady = Gate<bool>();
            var old = new RecognitionSocket { Aborted = () => first.TrySetException(new OperationCanceledException("Aborted")) };
            var fresh = new RecognitionSocket();
            int opens = 0;
            var session = new DashScopeSession("test-key", false, async token =>
            {
                opens++; await freshReady.Task.WaitAsync(token); return fresh;
            }, clock);
            session.UsePreparedSocket(old, first.Task);
            f.Host.RecognitionOverride = () => session;
            if (failure == "send-stall") old.SendOverride = token => Task.Delay(Timeout.Infinite, token);
            Task start = f.Controller.ToggleAsync();
            byte[] before = [1, 2], during = [3, 4], after = [5, 6];
            f.Host.Microphones.Single().Emit(before);
            if (failure == "keepalive-abort") first.SetException(new OperationCanceledException("Aborted"));
            else if (failure == "transport-error") first.SetException(new WebSocketException());
            else
            {
                clock.Advance(TimeSpan.FromMilliseconds(2999));
                Check(opens == 0, failure + ": prepared task gets its full three-second confirmation budget");
                clock.Advance(TimeSpan.FromMilliseconds(1));
            }
            await Until(() => opens == 1);
            Check(f.Host.Overlays.Last() == OverlayState.Reconnecting && f.Host.CancelEnabled
                && old.Disposals == 1 && old.Audio.Count == 0,
                failure + ": silent transport failure shows reconnecting and replaces the socket before sending audio");
            f.Host.Microphones.Single().Emit(during);
            if (failure == "cancel-during-reconnect")
            {
                await f.Controller.CancelAsync(); await start;
                Check(f.Controller.IsIdle && !f.Host.CancelEnabled && f.Host.Results.Count == 0,
                    "Escape during reconnect cancels without a replacement error or stale overlay");
                continue;
            }
            if (failure == "stop-during-reconnect") await f.Controller.StopAsync();
            fresh.Respond("""{"header":{"event":"task-started"}}"""); freshReady.SetResult(true);
            await start;
            Check(f.Host.Overlays.Last() == (failure == "stop-during-reconnect" ? OverlayState.Finishing : OverlayState.Recording),
                failure + ": fresh task readiness respects recording versus already stopped feedback");
            if (failure == "stop-during-reconnect") after = [];
            else f.Host.Microphones.Single().Emit(after);
            await f.Controller.StopAsync(); await f.Controller.Completion;
            Check(f.Controller.IsIdle && fresh.Audio.SequenceEqual(before.Concat(during).Concat(after))
                && fresh.Actions.SequenceEqual(["run-task", "finish-task"]) && opens == 1 && fresh.Disposals == 1,
                failure + ": reconnect preserves all buffered/live audio with one replacement and no probe task");
        }
        foreach (string outcome in new[] { "healthy", "cancel", "outer-deadline", "fresh-failure", "provider-denied", "late-response" })
        {
            var clock = new DeadlineClock();
            var first = Gate<JsonDocument>();
            var old = new RecognitionSocket(); var fresh = new RecognitionSocket();
            int opens = 0;
            await using var session = new DashScopeSession("test-key", false, _ =>
            {
                opens++; return outcome == "fresh-failure"
                    ? Task.FromException<WebSocket>(new WebSocketException()) : Task.FromResult<WebSocket>(fresh);
            }, clock);
            session.UsePreparedSocket(old, first.Task);
            using var caller = new CancellationTokenSource(TimeSpan.FromSeconds(20), clock);
            Task connecting = session.ConnectAsync(caller.Token);
            if (outcome == "healthy") first.SetResult(JsonDocument.Parse("""{"header":{"event":"task-started"}}"""));
            else if (outcome == "provider-denied") first.SetResult(JsonDocument.Parse("""{"header":{"event":"task-failed","error_code":"InvalidApiKey","error_message":"denied"}}"""));
            else if (outcome == "cancel")
            {
                caller.Cancel(); clock.Advance(TimeSpan.FromSeconds(3));
            }
            else if (outcome == "outer-deadline")
            {
                clock.Advance(TimeSpan.FromSeconds(3)); await Until(() => opens == 1);
                clock.Advance(TimeSpan.FromSeconds(17));
            }
            else
            {
                clock.Advance(TimeSpan.FromSeconds(3));
                if (outcome == "late-response") fresh.Respond("""{"header":{"event":"task-started"}}""");
            }
            try
            {
                await connecting;
                Check(outcome is "healthy" or "late-response", outcome + ": only acknowledged tasks succeed");
            }
            catch (Exception error) when (error is OperationCanceledException or WebSocketException or RecognitionAuthorizationException)
            {
                Check(outcome is "cancel" or "outer-deadline" or "fresh-failure" or "provider-denied",
                    outcome + ": cancellation, provider denial and fresh failure propagate");
            }
            Check(opens == (outcome is "fresh-failure" or "late-response" or "outer-deadline" ? 1 : 0),
                outcome + ": never retry healthy transport, caller cancellation or provider errors; never loop on fresh failure");
            if (outcome == "late-response")
            {
                using var late = JsonDocument.Parse("""{"header":{"event":"task-started"}}""");
                first.SetResult(late);
                await Until(() => { try { _ = late.RootElement.GetProperty("header"); return false; } catch (ObjectDisposedException) { return true; } });
                Check(true, "abandoned prepared read disposes its late response without affecting the replacement");
            }
            else first.TrySetException(new OperationCanceledException("Aborted"));
        }
    }
}
