using System.IO;
using Avalonia.Threading;

namespace Verbic;

internal enum UpdateStage { Idle, Checking, Latest, Downloading, Ready, Failed, Applying }

internal sealed record UpdatePort(Func<bool> CanInstall, Func<PendingUpdate, bool, string, bool, CancellationToken, Task> Handoff);

internal sealed class SoftwareUpdates : IDisposable
{
    readonly AppState state;
    readonly UpdatePort port;
    readonly Action quit;
    readonly ReleaseUpdate source;
    readonly CancellationTokenSource lifetime = new();
    readonly DispatcherTimer daily = new() { Interval = TimeSpan.FromDays(1) };
    CancellationTokenSource? request;
    bool enabled, manual, disposed;
    PendingUpdate? pending;
    TaskCompletionSource? finished;

    public SoftwareUpdates(AppState state, UpdatePort port, Action quit)
    {
        this.state = state;
        this.port = port;
        this.quit = quit;
        source = new(CacheDirectory, state.Platform == PlatformKind.MacOS);
        state.CheckUpdates = () => Check(true);
        state.ApplyUpdate = () => Apply(false);
        daily.Tick += (_, _) => _ = Check(false);
        state.SettingsChanged += Configure;
        state.DataRestored += Configure;
    }

    internal static string CacheDirectory => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Verbic.Updates");
    internal static string LockPath => Path.Combine(CacheDirectory, "applying.lock");
    internal static bool InstallerRunning()
    {
        if (!File.Exists(LockPath)) return false;
        try { using var probe = File.Open(LockPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None); return false; }
        catch (IOException) { return true; }
    }

    public async Task<bool> ApplyAtLaunch(bool quiet)
    {
        try
        {
            source.CleanInstalledPackages();
            // Windows handles a staged cold update before initializing Avalonia.
            if (state.Platform == PlatformKind.Windows) return false;
            pending = source.ReadPending();
            if (pending is null) return false;
            if (!port.CanInstall()) { source.Consume(); pending = null; return false; }
            state.Update(UpdateStage.Ready, pending.Manifest.Version);
            return await Apply(quiet);
        }
        catch (Exception ex) when (ReleaseUpdate.ExpectedFailure(ex)) { return false; }
    }

    public void Configure()
    {
        if (disposed || enabled == state.Config.AutomaticUpdates) return;
        enabled = state.Config.AutomaticUpdates;
        if (enabled) { daily.Start(); _ = Check(false); }
        else
        {
            daily.Stop();
            if (!manual && request is not null) { request.Cancel(); state.Update(UpdateStage.Idle); }
        }
    }

    async Task Check(bool user)
    {
        if (disposed || state.Installing || (!user && !enabled)) return;
        if (request is { IsCancellationRequested: true } && finished is { } previous)
        {
            await previous.Task;
            await Check(user);
            return;
        }
        if (pending is not null) { state.Update(UpdateStage.Ready, pending.Manifest.Version); return; }
        manual |= user;
        if (request is not null)
        {
            if (user && state.UpdateStage == UpdateStage.Idle) state.Update(UpdateStage.Checking);
            if (user && state.UpdateStage == UpdateStage.Downloading) state.Update(UpdateStage.Downloading, state.UpdateVersion);
            return;
        }
        using var active = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        var completion = finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        request = active;
        if (manual) state.Update(UpdateStage.Checking);
        try
        {
            var progress = new Progress<string>(version =>
            {
                if (request == active && !active.IsCancellationRequested)
                    state.Update(UpdateStage.Downloading, version, manual);
            });
            pending = await Task.Run(() => source.CheckAsync(((IProgress<string>)progress).Report, active.Token));
            if (pending is not null && !port.CanInstall()) { pending = null; source.Consume(); throw new IOException(); }
            if (!active.IsCancellationRequested) state.Update(pending is not null ? UpdateStage.Ready : manual ? UpdateStage.Latest : UpdateStage.Idle, pending?.Manifest.Version);
        }
        catch (Exception ex) when (ReleaseUpdate.ExpectedFailure(ex))
        {
            if (!disposed) state.Update(manual && !active.IsCancellationRequested ? UpdateStage.Failed : UpdateStage.Idle);
        }
        finally { manual = false; request = null; finished = null; completion.SetResult(); }
    }

    public async Task<bool> Apply(bool quiet)
    {
        if (pending is null || !state.CanInstallUpdate || disposed) return false;
        state.Installing = true;
        state.SuspendShortcut();
        state.Update(UpdateStage.Applying, pending.Manifest.Version);
        try
        {
            var verified = source.ReadPending() ?? throw new InvalidDataException();
            if (!port.CanInstall()) throw new IOException();
            var asset = state.Platform == PlatformKind.MacOS ? verified.Manifest.Mac : verified.Manifest.Windows;
            using var package = await ReleaseUpdate.OpenVerifiedAsync(verified.Package, asset, lifetime.Token);
            lifetime.Token.ThrowIfCancellationRequested();
            source.Consume(); // a failed or interrupted handoff must never loop on launch
            await port.Handoff(verified, quiet, L10n.Get("Update.Applying"), state.Themes.IsDark, lifetime.Token);
            quit();
            return true;
        }
        catch (Exception ex) when (ReleaseUpdate.ExpectedFailure(ex) || ex is System.ComponentModel.Win32Exception or TimeoutException)
        {
            pending = null;
            if (File.Exists(source.Pointer)) { try { source.Consume(); } catch (IOException) { } }
            state.Installing = false;
            if (!state.Exiting) state.ResumeShortcut();
            state.Update(UpdateStage.Idle);
            return false;
        }
    }

    public void Dispose()
    {
        disposed = true;
        state.SettingsChanged -= Configure;
        state.DataRestored -= Configure;
        daily.Stop();
        lifetime.Cancel();
        source.Dispose();
        lifetime.Dispose();
    }
}

internal sealed partial class AppState
{
    public bool StableBuild { get; set; } = ReleaseUpdate.Stable;
    public bool Installing { get; set; }
    public bool CanInstallUpdate => !Installing && !Exiting && !TransferringData && SettingsActivity == SettingsActivity.None &&
        (Dictation is null || (Dictation.IsIdle && !Dictation.HasVolatileRetry && Dictation.WaitForAudioReleaseAsync().IsCompletedSuccessfully &&
        Dictation.WaitForClipboardReleaseAsync().IsCompletedSuccessfully));
    public UpdateStage UpdateStage { get; private set; }
    public string? UpdateVersion { get; private set; }
    public bool ShowDownload { get; private set; }
    public Func<Task>? CheckUpdates { get; set; }
    public Func<Task>? ApplyUpdate { get; set; }
    public event Action? UpdatesChanged;
    public void Update(UpdateStage stage, string? version = null, bool visible = true)
    {
        UpdateStage = stage; UpdateVersion = version; ShowDownload = visible;
        UpdatesChanged?.Invoke();
    }
    public string UpdateMessage => UpdateStage switch
    {
        UpdateStage.Checking => L10n.Get("Update.Checking"),
        UpdateStage.Latest => L10n.Get("Update.Latest"),
        UpdateStage.Downloading when ShowDownload => L10n.Format("Update.Downloading", UpdateVersion),
        UpdateStage.Ready => L10n.Format("Update.Ready", UpdateVersion),
        UpdateStage.Failed => L10n.Get("Update.Failed"),
        UpdateStage.Applying => L10n.Get("Update.Applying"),
        _ => ""
    };
    public string VersionLabel => StableBuild ? L10n.Format("Update.Version", ReleaseUpdate.Current) :
        L10n.Format("Update.DevVersion", ReleaseUpdate.Current, ShortBuild);
    static string ShortBuild => ReleaseUpdate.Build.Split(['+', '.']).LastOrDefault(s => s.Length >= 7 && s.All(Uri.IsHexDigit))?[..7] ?? "dev";
}
