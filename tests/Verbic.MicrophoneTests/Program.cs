using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Verbic;

int checks = 0;
void Check(bool ok, string label)
{
    if (!ok) throw new Exception(label);
    Console.WriteLine("PASS " + label); checks++;
}
using (var monitor = new AudioSampleBuffer(recordAudio: false))
{
    int frames = 0; monitor.Frame += _ => ++frames;
    float[] sound = Enumerable.Repeat(0.5f, 4096).ToArray();
    for (int i = 0; i < 400; i++) monitor.Append(sound);
    Check(monitor.Length == 0 && monitor.Snapshot().Length == 0 && frames == 0, "level-only-mode-never-retains-or-emits-pcm");
    Check(Math.Abs(monitor.Append(sound) - 0.5f) < 0.0001f, "level-only-mode-computes-rms");
    Check(monitor.Append(new float[320]) == 0 && monitor.Append([]) == 0, "silence-and-empty-frames-have-zero-level");
}
using (var recording = new AudioSampleBuffer())
{
    var frames = new List<byte[]>(); recording.Frame += frames.Add;
    recording.Append([-2f, -0.5f, 0f, 0.5f, 2f]);
    byte[] pcm = recording.Snapshot();
    short[] values = Enumerable.Range(0, 5).Select(i => BinaryPrimitives.ReadInt16LittleEndian(pcm.AsSpan(i * 2, 2))).ToArray();
    Check(values.SequenceEqual(new short[] { -32768, -16384, 0, 16384, 32767 }), "recording-keeps-clipping-and-pcm16-encoding");
    Check(recording.Length == 10 && frames.Count == 1, "snapshot-flushes-tail-once");
    Check(recording.Snapshot().SequenceEqual(pcm) && frames.Count == 1, "repeated-snapshot-does-not-duplicate-audio");
}
using (var recording = new AudioSampleBuffer())
{
    var frames = new List<byte[]>(); recording.Frame += frames.Add;
    recording.Append(new float[800]);
    Check(recording.Length == 1600 && frames.Count == 0, "partial-frame-is-counted-without-early-send");
    recording.Append(new float[1000]);
    Check(frames.Count == 1 && frames[0].Length == 3200, "recording-emits-100ms-frames");
    Check(recording.Snapshot().Length == 3600 && frames[1].Length == 400, "stop-keeps-final-partial-frame");
}

var callbacks = new Queue<Action>();
var devices = new List<FakeLevelSource>();
DateTimeOffset clock = DateTimeOffset.UtcNow;
using var test = new MicrophoneTestSession(id =>
{
    var source = new FakeLevelSource(id); devices.Add(source); return source;
}, callbacks.Enqueue, () => clock);
void Drain() { while (callbacks.TryDequeue(out var action)) action(); }
Check(!test.IsRunning && devices.Count == 0, "constructing-settings-does-not-open-microphone");
test.Start("first");
Check(test.IsRunning && devices[0].Started && devices[0].Id == "first", "explicit-test-opens-selected-device");
clock = clock.AddSeconds(4); test.Tick();
Check(test.Status.Contains("暂未检测"), "missing-input-is-distinct-from-device-error");
devices[0].Emit(0.1f); Drain(); test.Tick();
Check(test.Level > 0 && test.Status.Contains("已检测"), "input-frames-drive-level-and-feedback");
float before = test.Level;
devices[0].Emit(0); Drain(); test.Tick();
Check(test.Level < before, "silence-decays-meter");
for (int i = 0; i < 40; i++) { clock = clock.AddMilliseconds(50); test.Tick(); }
Check(test.Level == 0, "meter-returns-to-zero-after-silence");

devices[0].Emit(1); // Queued callback from the previous source must not reach the new meter.
test.Start("second"); Drain();
Check(devices[0].Disposed && devices[1].Started && devices[1].Id == "second", "switching-releases-old-device-before-new-test");
test.Tick(); Check(test.Level == 0, "late-old-device-frame-is-ignored");
devices[1].Emit(0.2f); Drain(); test.Tick();
clock = clock.AddSeconds(2);
for (int i = 0; i < 40; i++) test.Tick();
Check(test.Level == 0, "missing-callbacks-do-not-leave-stale-level");
devices[1].Error(new COMException("access denied", unchecked((int)0x80070005))); Drain();
Check(!test.IsRunning && devices[1].Disposed && test.Status.Contains("隐私权限"), "permission-error-stops-test-with-actionable-feedback");

test.Start(null);
Check(devices[2].Id is null, "system-default-device-is-explicitly-supported");
devices[2].Error(new COMException("unplugged", unchecked((int)0x88890004))); Drain();
Check(!test.IsRunning && test.Status.Contains("断开") && devices[2].Disposed, "device-disconnect-releases-test-source");
test.Start("fourth"); devices[3].Emit(0.8f); test.Stop(); Drain();
Check(!test.IsRunning && devices[3].Disposed && test.Level == 0, "closing-test-releases-device-and-ignores-queued-frame");
test.Stop(); Check(devices[3].DisposeCount == 1, "repeated-stop-does-not-dispose-twice");

using (var missing = new MicrophoneTestSession(_ => throw new COMException("not found", unchecked((int)0x80070490)), a => a()))
{
    missing.Start("missing");
    Check(!missing.IsRunning && missing.Status.Contains("不可用"), "unavailable-device-factory-error-is-reported");
}
var startFailure = new FakeLevelSource("broken") { StartError = new InvalidOperationException("cannot start capture") };
using (var broken = new MicrophoneTestSession(_ => startFailure, a => a()))
{
    broken.Start("broken");
    Check(!broken.IsRunning && startFailure.Disposed && broken.Status.Contains("cannot start capture"), "start-failure-releases-allocated-source");
}
using (var sealedBuffer = new AudioSampleBuffer())
{
    var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    sealedBuffer.Frame += _ => { entered.TrySetResult(); release.Task.GetAwaiter().GetResult(); };
    Task append = Task.Run(() => sealedBuffer.Append(new float[1600]));
    await entered.Task;
    byte[] saved = await Task.Run(sealedBuffer.Seal).WaitAsync(TimeSpan.FromSeconds(2));
    Check(saved.Length == 3200, "sealing-and-snapshot-do-not-wait-for-a-blocked-frame-callback");
    release.SetResult(); await append;
    sealedBuffer.Append(new float[1600]);
    Check(sealedBuffer.Length == 3200 && sealedBuffer.Snapshot().SequenceEqual(saved), "late-native-frames-cannot-grow-or-change-sealed-pcm");
}
Console.WriteLine($"{checks} checks passed.");

sealed class FakeLevelSource(string? id) : IAudioLevelSource
{
    public string? Id => id;
    public bool Started { get; private set; }
    public bool Disposed => DisposeCount > 0;
    public int DisposeCount { get; private set; }
    public Exception? StartError { get; init; }
    public event Action<float>? Level;
    public event Action<Exception>? Failed;
    public void Start() { if (StartError is not null) throw StartError; Started = true; }
    public void Emit(float level) => Level?.Invoke(level);
    public void Error(Exception error) => Failed?.Invoke(error);
    public void Dispose() => DisposeCount++;
}
