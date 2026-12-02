using System.Diagnostics;
using System.Buffers.Binary;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace Verbic;

// Native start failures carry the negative code from verbic_audio_start; runtime failures
// reported through Failed use code 0.
internal sealed class MacAudioException(string message, int code = 0) : Exception(message)
{
    public int Code { get; } = code;
}

// Mirrors the Windows Microphone: 16 kHz mono 16-bit PCM in 100 ms Frame events (from
// AudioSampleBuffer), Level as the RMS (0..1) of each native delivery, and Failed for device
// errors and handler exceptions. Events run on the session's native serial queue, never
// concurrently. Only Start opens the device, which is when macOS may ask for access.
// IAudioRecording is the DictationController's view of it, as with the Windows Microphone.
internal sealed partial class MacMicrophone : IAudioRecording
{
    readonly string? deviceId;
    readonly object gate = new();
    readonly object lifecycle = new();
    readonly AudioSampleBuffer samples;
    GCHandle handle;
    long session;
    Task? stopping;
    // started/disposed are guarded by lifecycle, released by gate.
    bool started, disposed, released;

    public event Action<byte[]>? Frame { add => samples.Frame += value; remove => samples.Frame -= value; }
    public event Action<long>? FirstAudio;
    public event Action<float>? Level;
    public event Action<Exception>? Failed;
    public double Seconds { get { lock (gate) return samples.Length / 32000.0; } }

    public static List<MicrophoneChoice> Devices()
    {
        var (devices, defaultUid) = ReadDevices();
        return Choices(devices, defaultUid);
    }

    // Same rules as Windows: a default entry (Id null) leads a non-empty list and is marked
    // unavailable when the system has no usable default input.
    internal static List<MicrophoneChoice> Choices(IReadOnlyList<(string Uid, string Name)> devices, string? defaultUid)
    {
        List<MicrophoneChoice> choices = devices.Select(d => new MicrophoneChoice(d.Uid, d.Name)).ToList();
        if (choices.Count > 0)
        {
            int selected = defaultUid is null ? -1 : devices.ToList().FindIndex(d => d.Uid == defaultUid);
            choices.Insert(0, selected >= 0
                ? new(null, L10n.Format("Microphone.DefaultDevice", devices[selected].Name)) { DefaultDeviceName = devices[selected].Name }
                : new(null, L10n.Get("Microphone.DefaultUnavailable"), false));
        }
        return choices;
    }

    // Device resolution belongs to native start; constructing this object never enumerates hardware.
    public MacMicrophone(string? id, bool recordAudio = true)
    {
        deviceId = id;
        samples = new AudioSampleBuffer(recordAudio);
    }

    public unsafe void Start()
    {
        lock (lifecycle)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (started) throw new InvalidOperationException("The microphone has already been started.");
            handle = GCHandle.Alloc(this);
            long result = verbic_audio_start(deviceId, &OnFrame, &OnError, GCHandle.ToIntPtr(handle), &OnFirstAudio);
            if (result <= 0) { handle.Free(); throw StartError(result); }
            session = result;
            started = true;
        }
    }

    // Stopping delivers the native tail before the snapshot. Off the caller's thread so a
    // handler that synchronously waits on that thread cannot deadlock the stop.
    public async Task<byte[]> StopAsync()
    {
        await StopOnce();
        return samples.Snapshot();
    }

    public byte[] Snapshot() => samples.Snapshot();
    public byte[] Seal() => samples.Seal();

    Task StopOnce()
    {
        lock (lifecycle) return stopping ??= Task.Run(StopSession);
    }

    public static void SaveWav(byte[] pcm, string path)
    {
        using var file = File.Create(path);
        WriteWav(file, pcm);
    }

    // Canonical 44-byte RIFF/WAVE header: PCM, 1 channel, 16 kHz, 16 bits.
    internal static void WriteWav(Stream stream, ReadOnlySpan<byte> pcm)
    {
        Span<byte> header = stackalloc byte[44];
        "RIFF"u8.CopyTo(header);
        BinaryPrimitives.WriteInt32LittleEndian(header[4..], 36 + pcm.Length);
        "WAVEfmt "u8.CopyTo(header[8..]);
        BinaryPrimitives.WriteInt32LittleEndian(header[16..], 16);
        BinaryPrimitives.WriteInt16LittleEndian(header[20..], 1);
        BinaryPrimitives.WriteInt16LittleEndian(header[22..], 1);
        BinaryPrimitives.WriteInt32LittleEndian(header[24..], 16000);
        BinaryPrimitives.WriteInt32LittleEndian(header[28..], 32000);
        BinaryPrimitives.WriteInt16LittleEndian(header[32..], 2);
        BinaryPrimitives.WriteInt16LittleEndian(header[34..], 16);
        "data"u8.CopyTo(header[36..]);
        BinaryPrimitives.WriteInt32LittleEndian(header[40..], pcm.Length);
        stream.Write(header);
        stream.Write(pcm);
    }

    public void Dispose()
    {
        lock (lifecycle)
        {
            if (disposed) return;
            disposed = true;
        }
        StopOnce().GetAwaiter().GetResult();
        lock (gate)
        {
            released = true;
            samples.Dispose();
        }
    }

    // Inverse of AudioSampleBuffer's encoding, so re-encoding returns the native samples exactly.
    internal static void Decode(ReadOnlySpan<short> pcm, Span<float> destination)
    {
        for (int i = 0; i < pcm.Length; i++) destination[i] = pcm[i] / (pcm[i] < 0 ? 32768f : 32767f);
    }

    // The native call is made outside the lock: a stop requested from inside a callback runs
    // inline on the native queue, while another thread's stop waits for that queue.
    void StopSession()
    {
        long current;
        lock (lifecycle)
        {
            current = session;
            session = 0;
        }
        if (current == 0) return;
        verbic_audio_stop(current);
        handle.Free();
    }

    void Receive(float[] block)
    {
        try
        {
            lock (gate)
            {
                if (released) return;
                float rms = samples.Append(block);
                Level?.Invoke(rms);
            }
        }
        catch (Exception error) { Failed?.Invoke(error); }
    }

    [UnmanagedCallersOnly]
    static void OnFirstAudio(nint context, ulong elapsedNanoseconds)
    {
        long at = Stopwatch.GetTimestamp() - (long)(elapsedNanoseconds * (double)Stopwatch.Frequency / 1_000_000_000);
        if (GCHandle.FromIntPtr(context).Target is MacMicrophone microphone)
            MacNative.Dispatch(null, () => microphone.FirstAudio?.Invoke(at));
    }

    [UnmanagedCallersOnly]
    static unsafe void OnFrame(nint context, short* data, int count)
    {
        if (count <= 0 || GCHandle.FromIntPtr(context).Target is not MacMicrophone microphone) return;
        var block = new float[count];
        Decode(new ReadOnlySpan<short>(data, count), block);
        MacNative.Dispatch(null, () => microphone.Receive(block));
    }

    [UnmanagedCallersOnly]
    static unsafe void OnError(nint context, byte* message)
    {
        if (GCHandle.FromIntPtr(context).Target is not MacMicrophone microphone) return;
        var error = new MacAudioException(Marshal.PtrToStringUTF8((nint)message) ?? "The microphone stopped.");
        MacNative.Dispatch(null, () => microphone.Failed?.Invoke(error));
    }

    static MacAudioException StartError(long code) => new(code switch
    {
        -2 => "The selected microphone was not found.",
        -3 => "Microphone access is denied in System Settings.",
        -4 => "The microphone could not be selected.",
        -5 => "The microphone reports no usable input format.",
        -6 => "The audio converter could not be created.",
        -7 => "The audio engine could not start.",
        _ => $"The microphone could not start ({code}).",
    }, (int)code);

    static (List<(string Uid, string Name)> Devices, string? DefaultUid) ReadDevices()
    {
        string json = MacNative.TakeString(verbic_audio_devices()) ?? throw new MacAudioException("The audio device list is unavailable.");
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        int status = root.GetProperty("status").GetInt32();
        if (status != 0) throw new MacAudioException($"The audio device list is unavailable (OSStatus {status}).", status);
        var devices = root.GetProperty("devices").EnumerateArray()
            .Select(d => (d.GetProperty("uid").GetString()!, d.GetProperty("name").GetString()!)).ToList();
        string? defaultUid = root.GetProperty("defaultUID").ValueKind == JsonValueKind.String ? root.GetProperty("defaultUID").GetString() : null;
        return (devices, defaultUid);
    }

    [LibraryImport(MacNative.Library)] private static partial nint verbic_audio_devices();
    [LibraryImport(MacNative.Library, StringMarshalling = StringMarshalling.Utf8)]
    private static unsafe partial long verbic_audio_start(string? deviceUid, delegate* unmanaged<nint, short*, int, void> frame, delegate* unmanaged<nint, byte*, void> error, nint context, delegate* unmanaged<nint, ulong, void> firstAudio);
    [LibraryImport(MacNative.Library)] private static partial int verbic_audio_stop(long handle);
}
