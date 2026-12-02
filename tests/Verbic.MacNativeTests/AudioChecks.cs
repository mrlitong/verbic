using System.Buffers.Binary;

namespace Verbic;

// Enumerates devices and constructs microphones without starting them: nothing here opens an
// input unit, so no microphone prompt can appear.
sealed class AudioChecks : ISelfTestSuite
{
    public string Name => "audio";

    public void Run(Report report)
    {
        var access = MacPermissions.Microphone;
        var enumeration = System.Diagnostics.Stopwatch.StartNew();
        var choices = MacMicrophone.Devices();
        report.Info("audio.enumerationMilliseconds", enumeration.Elapsed.TotalMilliseconds.ToString("F2", System.Globalization.CultureInfo.InvariantCulture));
        for (int i = 0; i < 5; i++)
        {
            enumeration.Restart(); MacMicrophone.Devices(); enumeration.Stop();
            report.Info("audio.warmEnumerationMilliseconds." + i, enumeration.Elapsed.TotalMilliseconds.ToString("F2", System.Globalization.CultureInfo.InvariantCulture));
        }
        report.Info("audio.devices", (choices.Count == 0 ? 0 : choices.Count - 1).ToString());
        report.Check(choices.Count == 0 || (choices[0].Id is null && choices.Skip(1).All(c => c.Id is not null && c.Available)),
            "device list starts with the default entry and lists real devices by UID");

        DefaultEntryRules(report);
        WavHeader(report);
        PcmRoundTrip(report);
        Construction(report, choices);
        report.Check(MacPermissions.Microphone == access, "enumeration and construction leave microphone access unchanged", access.ToString());
    }

    static void DefaultEntryRules(Report report)
    {
        (string, string)[] devices = [("uid-a", "Desk Mic"), ("uid-b", "Headset")];
        report.Check(MacMicrophone.Choices([], null).Count == 0 && MacMicrophone.Choices([], "uid-a").Count == 0,
            "no devices means no default entry");
        var withDefault = MacMicrophone.Choices(devices, "uid-b");
        report.Check(withDefault.Count == 3 && withDefault[0] == new MicrophoneChoice(null, L10n.Format("Microphone.DefaultDevice", "Headset")) { DefaultDeviceName = "Headset" }
            && withDefault[1] == new MicrophoneChoice("uid-a", "Desk Mic") && withDefault[2] == new MicrophoneChoice("uid-b", "Headset"),
            "default entry names the default device and precedes the devices");
        var unavailable = new MicrophoneChoice(null, L10n.Get("Microphone.DefaultUnavailable"), false);
        report.Check(MacMicrophone.Choices(devices, null)[0] == unavailable && MacMicrophone.Choices(devices, "uid-missing")[0] == unavailable,
            "missing default input is listed as unavailable");
        report.Check(withDefault[1].ToString() == "Desk Mic", "choices display their name");
    }

    static void WavHeader(Report report)
    {
        byte[] pcm = [0x01, 0x00, 0xFF, 0x7F, 0x00, 0x80];
        byte[] expected =
        [
            .. "RIFF"u8, 42, 0, 0, 0, .. "WAVE"u8, .. "fmt "u8, 16, 0, 0, 0,
            1, 0, 1, 0, 0x80, 0x3E, 0, 0, 0x00, 0x7D, 0, 0, 2, 0, 16, 0,
            .. "data"u8, 6, 0, 0, 0, .. pcm,
        ];
        string path = Path.Combine(Path.GetTempPath(), $"verbic-selftest-{Guid.NewGuid():N}.wav");
        try
        {
            MacMicrophone.SaveWav(pcm, path);
            byte[] written = File.ReadAllBytes(path);
            report.Check(written.SequenceEqual(expected), "SaveWav writes a 16 kHz mono 16-bit PCM RIFF header", Convert.ToHexString(written));
            MacMicrophone.SaveWav([], path);
            written = File.ReadAllBytes(path);
            report.Check(written.Length == 44 && BinaryPrimitives.ReadInt32LittleEndian(written.AsSpan(4)) == 36
                && BinaryPrimitives.ReadInt32LittleEndian(written.AsSpan(40)) == 0, "SaveWav overwrites with an empty recording");
        }
        finally { File.Delete(path); }
    }

    // Native Int16 samples pass through float decoding and AudioSampleBuffer unchanged.
    static void PcmRoundTrip(Report report)
    {
        short[] all = Enumerable.Range(short.MinValue, 65536).Select(v => (short)v).ToArray();
        float[] decoded = new float[all.Length];
        MacMicrophone.Decode(all, decoded);
        using var buffer = new AudioSampleBuffer();
        var frames = new List<byte[]>();
        buffer.Frame += frames.Add;
        buffer.Append(decoded);
        byte[] pcm = buffer.Snapshot();
        bool same = pcm.Length == all.Length * 2;
        for (int i = 0; same && i < all.Length; i++) same = BinaryPrimitives.ReadInt16LittleEndian(pcm.AsSpan(i * 2)) == all[i];
        report.Check(same, "every Int16 sample survives decoding and re-encoding");
        report.Check(frames.Take(frames.Count - 1).All(f => f.Length == 3200) && frames.Sum(f => f.Length) == pcm.Length,
            "Frame events are 100 ms (3200 bytes) like Windows");
        report.Check(decoded.All(v => v is >= -1 and <= 1) && decoded[0] == -1 && decoded[^1] == 1, "decoded samples stay within -1..1");
    }

    static void Construction(Report report, List<MicrophoneChoice> choices)
    {
        using (var missing = new MacMicrophone("com.verbic.selftest.missing-device"))
            report.Check(missing.Seconds == 0, "construction defers device resolution until start");
        var microphone = new MacMicrophone(null, recordAudio: false);
        report.Check(microphone.Seconds == 0 && microphone.Snapshot().Length == 0, "unstarted microphone holds no audio");
        report.Check(microphone.StopAsync().Wait(TimeSpan.FromSeconds(4)), "stopping an unstarted microphone completes");
        microphone.Dispose();
        microphone.Dispose();
        bool rejected = false;
        try { microphone.Start(); } catch (ObjectDisposedException) { rejected = true; }
        report.Check(rejected, "disposed microphone cannot start");
    }
}
