using System.Buffers.Binary;
using System.IO;
using System.Runtime.ExceptionServices;
using System.Threading.Channels;

namespace Verbic;

internal sealed class SpeechPause
{
    int voiced, silent;
    internal static bool HasSpeech(ReadOnlySpan<byte> pcm)
    {
        double sum = 0;
        for (int i = 0; i + 1 < pcm.Length; i += 2)
        {
            double value = BinaryPrimitives.ReadInt16LittleEndian(pcm[i..]) / 32768d;
            sum += value * value;
        }
        return pcm.Length > 0 && sum / (pcm.Length / 2) >= .005 * .005;
    }
    internal bool Feed(ReadOnlySpan<byte> pcm)
    {
        if (HasSpeech(pcm)) { voiced += pcm.Length / 2; silent = 0; }
        else silent += pcm.Length / 2;
        // Require 200 ms of speech, then 800 ms of silence; ignore isolated clicks.
        return voiced >= 3200 && silent >= 12800;
    }
}

// The message model commits on finish-task. End a request at a speech pause so
// apps without editable ranges can receive finalized text before recording ends.
internal sealed class SentenceRecognitionSession(Func<IRecognitionSession> create) : IRecognitionSession
{
    IRecognitionSession? current;
    string completed = "";
    public event Action<Transcript>? Updated;

    public async Task ConnectAsync(CancellationToken token)
    {
        current = create();
        current.Updated += update => Updated?.Invoke(new(completed + update.Text, update.IsFinal, completed));
        await current.ConnectAsync(token);
    }

    public async Task<string> RunAsync(ChannelReader<byte[]> audio, CancellationToken token)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        var running = lifetime.Token;
        Channel<byte[]>? frames = null;
        Task<string>? result = null;
        ExceptionDispatchInfo? failure = null;
        bool finishing = false;
        var pause = new SpeechPause();
        var pending = new Queue<byte[]>();
        void BeginUpload()
        {
            frames = Channel.CreateBounded<byte[]>(100);
            finishing = false;
            result = Observe(current!.RunAsync(frames.Reader, running), frames);
            pause = new SpeechPause();
        }
        async Task<string> Observe(Task<string> task, Channel<byte[]> channel)
        {
            try
            {
                string text = await task;
                if (!finishing) throw new IOException(L10n.Get("Recognition.TaskEndedEarly"));
                return text;
            }
            catch (Exception error)
            {
                failure = ExceptionDispatchInfo.Capture(error);
                channel.Writer.TryComplete(error);
                lifetime.Cancel();
                throw;
            }
        }
        async Task Finish()
        {
            finishing = true;
            frames!.Writer.TryComplete();
            string text;
            try { text = await result!.WaitAsync(TimeSpan.FromSeconds(30), token); }
            catch (TimeoutException) { throw new TimeoutException(L10n.Get("App.ResultTimeout")); }
            completed += text;
            Updated?.Invoke(new(completed, true, completed));
            await DisposeAsync(); frames = null; result = null;
        }
        BeginUpload();
        try
        {
            await foreach (var frame in audio.ReadAllAsync(running))
            {
                if (frames is null)
                {
                    pending.Enqueue(frame);
                    while (pending.Count > 3) pending.Dequeue(); // Keep 300 ms before speech resumes.
                    if (!SpeechPause.HasSpeech(frame)) continue;
                    using var connect = CancellationTokenSource.CreateLinkedTokenSource(running);
                    connect.CancelAfter(TimeSpan.FromSeconds(20));
                    await ConnectAsync(connect.Token);
                    BeginUpload();
                    foreach (var buffered in pending) { await frames!.Writer.WriteAsync(buffered, running); pause.Feed(buffered); }
                    pending.Clear();
                }
                else
                {
                    await frames.Writer.WriteAsync(frame, running);
                    if (pause.Feed(frame)) await Finish();
                }
            }
            if (frames is not null) await Finish();
            return completed;
        }
        catch when (!token.IsCancellationRequested && failure is not null)
        {
            // The linked cancellation wakes both input waits and blocked writes;
            // report the recognition failure that caused it.
            failure.Throw();
            throw;
        }
        finally
        {
            lifetime.Cancel();
            frames?.Writer.TryComplete();
            await DisposeAsync();
            if (result is not null) { try { await result; } catch { } }
        }
    }

    public async ValueTask DisposeAsync()
    {
        var active = Interlocked.Exchange(ref current, null);
        if (active is not null) await active.DisposeAsync();
    }
}
