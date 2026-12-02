namespace Verbic;

public interface IAudioLevelSource : IDisposable
{
    event Action<float>? Level;
    event Action<Exception>? Failed;
    void Start();
}

// Owns a single local level source; UI dispatch keeps state on the settings thread.
internal sealed class MicrophoneTestSession(Func<string?, IAudioLevelSource> create,
    Action<Action> dispatch, Func<DateTimeOffset>? clock = null) : IDisposable
{
    readonly Func<DateTimeOffset> now = clock ?? (() => DateTimeOffset.UtcNow);
    IAudioLevelSource? source;
    Action<float>? onLevel;
    Action<Exception>? onError;
    int generation;
    float rms;
    DateTimeOffset startedAt, receivedAt;
    bool heardSound;
    public bool IsRunning => source is not null;
    public float Level { get; private set; }
    public string Status { get; private set; } = L10n.Get("MicrophoneTestSession.TestHint");
    public event Action? Changed;
    internal Action<DiagnosticEvent>? Diagnostic { get; set; }

    public void Start(string? deviceId)
    {
        Stop();
        int current = generation;
        try
        {
            source = create(deviceId);
            onLevel = value => dispatch(() =>
            {
                if (current != generation || !IsRunning) return;
                rms = value; receivedAt = now();
                if (value >= 0.01f) heardSound = true;
            });
            onError = error => dispatch(() => { if (current == generation && IsRunning) Fail(error); });
            source.Level += onLevel; source.Failed += onError;
            startedAt = receivedAt = now();
            Status = L10n.Get("MicrophoneTestSession.TestingLocally");
            source.Start();
            Changed?.Invoke();
        }
        catch (Exception error) { Fail(error); }
    }
    public void Tick()
    {
        if (!IsRunning) return;
        float current = now() - receivedAt > TimeSpan.FromMilliseconds(300) ? 0 : rms;
        float target = current > 0 ? Math.Clamp((20 * MathF.Log10(current) + 50) / 50, 0, 1) : 0;
        Level += (target - Level) * (target > Level ? 0.5f : 0.2f);
        if (Level < 0.005f) Level = 0;
        Status = heardSound ? L10n.Get("MicrophoneTestSession.SoundDetected")
            : now() - startedAt >= TimeSpan.FromSeconds(3) ? L10n.Get("MicrophoneTestSession.NoSound")
            : L10n.Get("MicrophoneTestSession.TestingLocally");
        Changed?.Invoke();
    }
    public void Stop()
    {
        ++generation;
        var previous = source; source = null;
        if (previous is not null)
        {
            previous.Level -= onLevel; previous.Failed -= onError;
            previous.Dispose();
        }
        rms = Level = 0; heardSound = false;
        Status = L10n.Get("MicrophoneTestSession.TestHint");
        Changed?.Invoke();
    }
    void Fail(Exception error)
    {
        Diagnostic?.Invoke(DiagnosticEvent.FailureEvent(DiagnosticArea.Microphone, error));
        Stop();
        Status = error.HResult switch
        {
            unchecked((int)0x80070005) => L10n.Get("MicrophoneTestSession.AccessDenied"),
            unchecked((int)0x80070490) or unchecked((int)0x88890004) => L10n.Get("MicrophoneTestSession.Disconnected"),
            _ => L10n.Get("MicrophoneTestSession.TestFailed") + error.Message
        };
        Changed?.Invoke();
    }
    public void Dispose() => Stop();
}
