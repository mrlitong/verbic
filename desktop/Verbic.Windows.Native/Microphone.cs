using System.Diagnostics;
using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace Verbic;

public sealed class Microphone : IAudioRecording
{
    readonly MMDevice device;
    readonly WasapiCapture capture;
    readonly BufferedWaveProvider input;
    readonly WdlResamplingSampleProvider resampler;
    readonly TaskCompletionSource stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly object gate = new();
    readonly AudioSampleBuffer samples;
    public event Action<byte[]>? Frame { add => samples.Frame += value; remove => samples.Frame -= value; }
    public event Action<long>? FirstAudio;
    int firstAudio;
    public event Action<float>? Level;
    public event Action<Exception>? Failed;
    public double Seconds { get { lock (gate) return samples.Length / 32000.0; } }
    public static List<MicrophoneChoice> Devices()
    {
        using var enumerator = new MMDeviceEnumerator();
        List<MicrophoneChoice> choices = [];
        foreach (var d in enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active))
        {
            using (d)
            {
                // FriendlyName does Contains + indexer: both scan the COM property table.
                // One indexer scan suffices; preserve NAudio's missing-name behavior.
                var name = d.Properties[PropertyKeys.PKEY_Device_FriendlyName];
                choices.Add(new(d.ID, name is null ? d.FriendlyName : (string)name.Value));
            }
        }
        if (choices.Count > 0)
        {
            try
            {
                using var selected = enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Console);
                // The active list already contains the name; do not rescan its property store.
                string? name = choices.FirstOrDefault(d => d.Id == selected.ID)?.Name;
                choices.Insert(0, name is null ? new(null, L10n.Get("Microphone.DefaultUnavailable"), false)
                    : new(null, L10n.Format("Microphone.DefaultDevice", name)) { DefaultDeviceName = name });
            }
            catch (COMException error) when (error.HResult == unchecked((int)0x80070490))
            { choices.Insert(0, new(null, L10n.Get("Microphone.DefaultUnavailable"), false)); }
        }
        return choices;
    }
    public Microphone(string? id, bool recordAudio = true)
    {
        samples = new AudioSampleBuffer(recordAudio);
        using var enumerator = new MMDeviceEnumerator();
        device = id is null ? enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Console) : enumerator.GetDevice(id);
        try
        {
            capture = new WasapiCapture(device);
            try
            {
                input = new BufferedWaveProvider(capture.WaveFormat) { ReadFully = false, BufferDuration = TimeSpan.FromSeconds(5) };
                ISampleProvider mono = input.ToSampleProvider();
                if (mono.WaveFormat.Channels == 2) mono = new StereoToMonoSampleProvider(mono);
                if (mono.WaveFormat.Channels != 1) throw new NotSupportedException(L10n.Get("Microphone.UnsupportedChannels"));
                resampler = new WdlResamplingSampleProvider(mono, 16000);
            }
            catch { capture.Dispose(); throw; }
        }
        catch { device.Dispose(); samples.Dispose(); throw; }
        capture.DataAvailable += (_, e) =>
        {
            try
            {
                if (e.BytesRecorded > 0 && Interlocked.Exchange(ref firstAudio, 1) == 0)
                    FirstAudio?.Invoke(Stopwatch.GetTimestamp());
                lock (gate)
                {
                    input.AddSamples(e.Buffer, 0, e.BytesRecorded);
                    float[] block = new float[4096]; int count; float sum = 0; int total = 0;
                    while ((count = resampler.Read(block, 0, block.Length)) > 0)
                    {
                        float rms = samples.Append(block.AsSpan(0, count));
                        sum += rms * rms * count; total += count;
                    }
                    if (total > 0) Level?.Invoke(MathF.Sqrt(sum / total));
                }
            }
            catch (Exception error) { Failed?.Invoke(error); }
        };
        capture.RecordingStopped += (_, e) => { if (e.Exception is not null) Failed?.Invoke(e.Exception); stopped.TrySetResult(); };
    }
    public void Start() => capture.StartRecording();
    public async Task<byte[]> StopAsync()
    {
        capture.StopRecording();
        await stopped.Task;
        return samples.Snapshot();
    }
    public byte[] Snapshot() => samples.Snapshot();
    public byte[] Seal() => samples.Seal();
    public static void SaveWav(byte[] pcm, string path)
    {
        using var writer = new WaveFileWriter(path, new WaveFormat(16000, 16, 1)); writer.Write(pcm, 0, pcm.Length);
    }
    public void Dispose() { capture.Dispose(); device.Dispose(); samples.Dispose(); }
}
