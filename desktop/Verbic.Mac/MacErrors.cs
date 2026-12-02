namespace Verbic;

// The native layer reports English diagnostics with codes (MacAudioException.Code, Keychain
// OSStatus). Before such an error reaches the result card or a settings page it is mapped
// here to the language pack; the diagnostic stays available as the inner exception.
internal static class MacErrors
{
    // HRESULT_FROM_WIN32(ERROR_NOT_FOUND): MicrophoneTestSession shows its "disconnected" text.
    const int DeviceNotFound = unchecked((int)0x80070490);

    public static Exception Localize(Exception error) => error switch
    {
        MacAudioException audio => new MacUserException(Describe(audio), audio, audio.Code is -2 or 0 ? DeviceNotFound : null),
        MacKeychainException keychain => new MacUserException(L10n.Format("Mac.KeychainFailed", keychain.Status), keychain),
        _ => error,
    };

    // -2: the selected device is gone; 0: the running device failed or the list is unavailable;
    // -3: access denied; -4…-7 and others: the device or engine could not start.
    internal static string Describe(MacAudioException error) => error.Code switch
    {
        -2 or 0 => L10n.Get("MicrophoneTestSession.Disconnected"),
        -3 => L10n.Get("Mac.MicrophoneDenied"),
        _ => L10n.Format("Mac.MicrophoneStartFailed", error.Code),
    };

    internal static string DescribeStart(Exception error, string? deviceId)
        => error.InnerException is MacAudioException audio ? audio.Code switch
        {
            -2 or 0 => MicrophoneStartError.Missing(deviceId),
            _ => Describe(audio),
        } : MicrophoneStartError.Describe(error, deviceId);

    public static T Run<T>(Func<T> action)
    {
        try { return action(); }
        catch (Exception error) when (error is MacAudioException or MacKeychainException) { throw Localize(error); }
    }

    public static void Run(Action action) => Run(() => { action(); return 0; });
}

internal sealed class MacUserException : Exception
{
    public MacUserException(string message, Exception diagnostic, int? hresult = null) : base(message, diagnostic)
    {
        if (hresult is { } value) HResult = value;
    }
}

// MacMicrophone as the dictation controller and the microphone test see it: the same
// events and lifetime, with start and device failures in the user's language.
internal sealed class LocalizedMicrophone : IAudioRecording
{
    readonly IAudioRecording inner;
    readonly Action<Exception> failed;
    public event Action<Exception>? Failed;

    // The self-test wraps a simulated device that raises the native exceptions.
    internal LocalizedMicrophone(IAudioRecording inner)
    {
        this.inner = inner;
        failed = error => Failed?.Invoke(MacErrors.Localize(error));
        inner.Failed += failed;
    }

    public static LocalizedMicrophone Open(string? id, bool recordAudio = true)
        => new(MacErrors.Run(() => new MacMicrophone(id, recordAudio)));

    public event Action<long>? FirstAudio { add => inner.FirstAudio += value; remove => inner.FirstAudio -= value; }
    public event Action<byte[]>? Frame { add => inner.Frame += value; remove => inner.Frame -= value; }
    public event Action<float>? Level { add => inner.Level += value; remove => inner.Level -= value; }
    public void Start() => MacErrors.Run(inner.Start);
    public Task<byte[]> StopAsync() => inner.StopAsync();
    public byte[] Snapshot() => inner.Snapshot();
    public byte[] Seal() => inner.Seal();
    public void Dispose() { inner.Failed -= failed; inner.Dispose(); }
}
