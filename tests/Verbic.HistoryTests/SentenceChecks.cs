using System.Buffers.Binary;
using System.Threading.Channels;
using Verbic;

internal static class SentenceChecks
{
    internal static async Task RunAsync(Action<bool, string> check)
    {
        byte[] speech = new byte[3200], silence = new byte[3200];
        for (int i = 0; i < speech.Length; i += 2) BinaryPrimitives.WriteInt16LittleEndian(speech.AsSpan(i), 1000);
        var pause = new SpeechPause();
        check(!pause.Feed(speech), "a single short sound does not end a segment");
        for (int i = 0; i < 10; i++) check(!pause.Feed(silence), "silence after a click does not split speech");

        var requests = new List<FakeSession>();
        await using var session = new SentenceRecognitionSession(() =>
        {
            var request = new FakeSession("sentence" + (requests.Count + 1) + "."); requests.Add(request); return request;
        });
        await session.ConnectAsync(CancellationToken.None);
        var updates = new List<string>(); session.Updated += update => updates.Add(update.ConfirmedText);
        var audio = Channel.CreateUnbounded<byte[]>();
        var result = session.RunAsync(audio.Reader, CancellationToken.None);
        foreach (byte[] frame in Enumerable.Repeat(speech, 3).Concat(Enumerable.Repeat(silence, 28))
            .Concat(Enumerable.Repeat(speech, 3)).Concat(Enumerable.Repeat(silence, 2))) await audio.Writer.WriteAsync(frame);
        audio.Writer.Complete();
        check(await result == "sentence1.sentence2.", "pause commits a sentence and recording continues into the next");
        check(requests.Count == 2 && requests.All(r => r.Frames.Count(f => f.Any(b => b != 0)) == 3),
            "pause segmentation preserves every speech frame without creating silence-only requests");
        check(updates.Contains("sentence1.") && updates.Last() == "sentence1.sentence2.", "committed sentences are published incrementally");
        check(requests.All(r => r.Disposals == 1), "completed segment connections are released once");

        var cancelled = new FakeSession("unused");
        await using var interrupted = new SentenceRecognitionSession(() => cancelled);
        using var cancellation = new CancellationTokenSource();
        await interrupted.ConnectAsync(cancellation.Token);
        var pending = Channel.CreateUnbounded<byte[]>();
        var running = interrupted.RunAsync(pending.Reader, cancellation.Token);
        cancellation.Cancel();
        try { await running; throw new Exception("Cancellation did not interrupt recognition"); }
        catch (OperationCanceledException) { check(cancelled.Disposals == 1, "cancel closes an active segment without waiting for more audio"); }

        foreach (int count in new[] { 0, 20, 150 })
        {
            var failed = new FaultSession();
            await using var wrapped = new SentenceRecognitionSession(() => failed);
            await wrapped.ConnectAsync(CancellationToken.None);
            var input = Channel.CreateUnbounded<byte[]>();
            for (int i = 0; i < count; i++) input.Writer.TryWrite(speech);
            var completion = wrapped.RunAsync(input.Reader, CancellationToken.None);
            var cause = new IOException("provider disconnected");
            failed.Result.SetException(cause);
            try { await completion.WaitAsync(TimeSpan.FromSeconds(2)); throw new Exception("Failure was not propagated"); }
            catch (IOException error) { check(ReferenceEquals(error, cause), $"original inner failure propagates with {count} queued frames, without ending input"); }
            check(failed.Disposals == 1, "failed sentence releases its connection once");
        }
    }

    sealed class FaultSession : IRecognitionSession
    {
        internal readonly TaskCompletionSource<string> Result = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Disposals;
        public event Action<Transcript>? Updated { add { } remove { } }
        public Task ConnectAsync(CancellationToken token) => Task.CompletedTask;
        public Task<string> RunAsync(ChannelReader<byte[]> audio, CancellationToken token) => Result.Task;
        public ValueTask DisposeAsync() { Disposals++; return ValueTask.CompletedTask; }
    }

    sealed class FakeSession(string text) : IRecognitionSession
    {
        internal readonly List<byte[]> Frames = [];
        internal int Disposals;
        public event Action<Transcript>? Updated;
        public Task ConnectAsync(CancellationToken token) => Task.CompletedTask;
        public async Task<string> RunAsync(ChannelReader<byte[]> audio, CancellationToken token)
        {
            await foreach (var frame in audio.ReadAllAsync(token)) { Frames.Add(frame); Updated?.Invoke(new("draft", false)); }
            return text;
        }
        public ValueTask DisposeAsync() { Disposals++; return ValueTask.CompletedTask; }
    }
}
