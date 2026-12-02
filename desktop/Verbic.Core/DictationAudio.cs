namespace Verbic;

// Waiting can finish before a driver call does. This owner keeps the actual tasks and
// their handles alive until they finish; a timeout never authorizes another capture.
internal sealed class DictationAudio(IDictationHost host, RecordingSoundQueue sounds, Action<IAudioRecording> configure,
    Action started, Action stopped, Action<Exception> report, TimeProvider clock)
{
    readonly CancellationTokenSource openingWait = new();
    Task permission = Task.CompletedTask, opening = Task.CompletedTask;
    Task<IDisposable?>? ducking;
    Task<AudioDucking?> soundOutput = Task.FromResult<AudioDucking?>(null);
    readonly CancellationTokenSource endReadySound = new();
    TaskCompletionSource? soundPairFinished;
    Task<bool>? startSound;
    Task<byte[]>? stopping;
    Task? microphoneRelease, outputRelease;
    Task? release, outputWait;
    Task? microphoneWait;
    bool retired, microphoneStarted;
    IAudioRecording? microphone;
    public IAudioRecording? Microphone => Volatile.Read(ref microphone);
    public Task PermissionReady { get; private set; } = Task.CompletedTask;
    public Task Startup { get; private set; } = Task.CompletedTask;
    public string WarningKey { get; private set; } = "";
    public bool MicrophoneReleased => microphoneRelease is { IsCompleted: true };
    public bool Released => MicrophoneReleased && outputRelease is { IsCompleted: true };
    public Task ReleasedTask => release ?? Task.CompletedTask;

    public void Start() => Startup = OpenAsync();

    async Task OpenAsync()
    {
        // Only a confirmed shortcut can reach the first system permission prompt.
        permission = host.AuthorizeMicrophoneAsync();
        PermissionReady = permission.WaitAsync(TimeSpan.FromSeconds(30), clock, openingWait.Token);
        await PermissionReady;
        openingWait.Token.ThrowIfCancellationRequested();
        ducking = host.StartAudioDuckingAsync();
        soundOutput = ObserveDuckingAsync();
        opening = host.StartMicrophoneAsync(() =>
        {
            var device = host.CreateMicrophone();
            Volatile.Write(ref microphone, device);
            configure(device);
            if (Volatile.Read(ref retired)) { device.Seal(); return; }
            device.Start();
            microphoneStarted = true;
            started();
        });
        await opening.WaitAsync(TimeSpan.FromSeconds(5), clock, openingWait.Token);
    }

    async Task<AudioDucking?> ObserveDuckingAsync()
    {
        try { return await ducking!.WaitAsync(TimeSpan.FromSeconds(1), clock) as AudioDucking; }
        catch (TimeoutException error)
        {
            report(error);
            if (WarningKey.Length == 0) WarningKey = "AudioDucking.Unavailable";
            // The open may already have changed volume. Restore its late lease once;
            // do not apply it to a later dictation.
            _ = RestoreAsync();
        }
        catch (Exception error)
        {
            report(error);
            WarningKey = error is OutputVolumeException { RestoreFailed: true }
                ? "AudioDucking.RestoreFailed" : "AudioDucking.Unavailable";
        }
        return null;
    }

    public void PlayStartSound()
    {
        if (soundPairFinished is not null) return;
        soundPairFinished = new(TaskCreationOptions.RunContinuationsAsynchronously);
        startSound = sounds.Enqueue(RecordingSound.Ready, soundOutput, endReadySound.Token);
    }

    void PlayEndSound()
    {
        if (Interlocked.Exchange(ref startSound, null) is not { } start) return;
        endReadySound.Cancel();
        _ = FinishSoundPairAsync(start);
    }

    async Task FinishSoundPairAsync(Task<bool> start)
    {
        try { await sounds.Enqueue(RecordingSound.Ended, soundOutput, CancellationToken.None, start).ConfigureAwait(false); }
        finally { soundPairFinished!.TrySetResult(); }
    }

    public Task<byte[]> StopAsync()
    {
        stopping ??= Task.Run(StopCaptureAsync);
        return stopping.WaitAsync(TimeSpan.FromSeconds(4), clock);
    }

    async Task<byte[]> StopCaptureAsync()
    {
        byte[] audio = await Microphone!.StopAsync().ConfigureAwait(false);
        PlayEndSound();
        stopped();
        return audio;
    }

    public byte[] Seal() => Microphone?.Seal() ?? [];

    // Used after normal stop as well as by termination. The actual stop must finish
    // before Dispose: on macOS it still owns the native callback's GCHandle.
    public Task ReleaseMicrophoneAsync() => microphoneWait ??= WaitForMicrophoneAsync();

    async Task WaitForMicrophoneAsync()
    {
        microphoneRelease ??= DisposeMicrophoneAsync();
        try { await microphoneRelease.WaitAsync(TimeSpan.FromSeconds(2), clock); }
        catch (TimeoutException error) { report(error); }
    }

    async Task DisposeMicrophoneAsync()
    {
        try
        {
            // Startup is the bounded view. Await the original operations too before
            // touching a device that may still be opening or executing a native stop.
            try { await Startup; } catch (Exception) { /* Observed by the controller. */ }
            try { await permission; } catch (Exception error) { if (Startup.Exception?.InnerException != error) report(error); }
            try { await opening; } catch (Exception error) { if (Startup.Exception?.InnerException != error) report(error); }
            var device = Microphone;
            if (device is null) return;
            device.Seal();
            if (microphoneStarted) stopping ??= Task.Run(StopCaptureAsync);
            if (stopping is { } stop)
            {
                try { await stop; }
                catch (Exception error) { report(error); }
            }
            await Task.Run(device.Dispose);
            PlayEndSound(); // A failed stop can still release the device through Dispose.
        }
        catch (Exception error) { report(error); }
        finally
        {
            Volatile.Write(ref microphone, null);
            stopping = null;
        }
    }

    async Task ReleaseOutputAsync()
    {
        bool restoring = false;
        try
        {
            // Startup may still be waiting for authorization. Retirement prevents it
            // from opening either device when authorization eventually completes.
            if (ducking is null) return;
            var lease = await ducking;
            if (lease is null) return;
            if (soundPairFinished is { } pair && soundOutput.IsCompletedSuccessfully && ReferenceEquals(lease, soundOutput.Result))
            {
                // On cancellation, native stop and volume release begin concurrently.
                // If the microphone stalls, restore now; its eventual end cue plays normally.
                await Task.WhenAny(pair.Task, Task.Delay(AudioDucking.PlaybackBudget, clock));
            }
            restoring = true;
            await Task.Run(lease.Dispose);
        }
        catch (Exception error)
        {
            report(error);
            bool failed = restoring || error is OutputVolumeException { RestoreFailed: true };
            WarningKey = failed ? "AudioDucking.RestoreFailed" : "AudioDucking.Unavailable";
        }
    }

    public void Retire()
    {
        Volatile.Write(ref retired, true);
        openingWait.Cancel();
    }

    public Task ReleaseAsync()
    {
        if (release is not null) return release;
        Retire();
        Seal();
        microphoneRelease ??= DisposeMicrophoneAsync();
        outputRelease ??= ReleaseOutputAsync();
        return release = Task.WhenAll(microphoneRelease, outputRelease);
    }

    public Task RestoreAsync() => outputWait ??= WaitForOutputAsync();

    async Task WaitForOutputAsync()
    {
        outputRelease ??= ReleaseOutputAsync();
        try { await outputRelease.WaitAsync(TimeSpan.FromSeconds(2), clock); }
        catch (TimeoutException error) { report(error); WarningKey = "AudioDucking.RestoreFailed"; }
    }
}
