using System.IO;
using System.Reflection;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;

namespace Verbic;

// Test data and in-memory platform services for --render-previews. Nothing here reads or
// writes the user's settings, history, dictionary, Keychain, microphone or clipboard.
internal static partial class PreviewDiagnostics
{
    // Offscreen capsules and cards never call their platform ports (FloatingChecks counts them).
    internal static readonly FloatingWindowPorts NoPlatformWindows = new(_ => { }, () => null);

    internal sealed class FakeKeys(string? key) : IKeyStore
    {
        public string? Key { get; private set; } = key;
        public string? Load(bool throwOnError = false) => Key;
        public void Save(string? key) => Key = key;
    }

    // Emits a steady level from a background timer, like a device callback would. Id is the
    // device the settings page asked for (null: the system default).
    internal sealed class FakeLevelSource(float level, string? id = null) : IAudioLevelSource
    {
        Timer? timer;
        public event Action<float>? Level;
        public event Action<Exception>? Failed { add { } remove { } }
        public string? Id => id;
        public bool Started { get; private set; }
        public int DisposeCount { get; private set; }
        public bool Disposed => DisposeCount > 0;
        public void Start() { Started = true; timer = new Timer(_ => Level?.Invoke(level), null, 0, 40); }
        public void Dispose() { DisposeCount++; timer?.Dispose(); timer = null; }
    }

    // The microphone list the settings page reads: the three sample devices, none, or an
    // enumeration failure. Checks switch it between refreshes, as plugging a device in or out would.
    internal sealed class FakeDevices
    {
        public bool Connected { get; set; } = true;
        public bool Fails { get; set; }
        public bool Many;
        public bool DefaultAvailable = true;
        public string DefaultName = "MacBook Pro Microphone";
        public int Calls;
        public Func<List<MicrophoneChoice>>? ReadOverride;
        public List<MicrophoneChoice> List()
        {
            Calls++;
            if (ReadOverride is { } read) return read();
            if (Fails) throw new InvalidOperationException("Simulated enumeration failure");
            if (Many) return [new(null, L10n.Format("Microphone.DefaultDevice", "USB Audio")) { DefaultDeviceName = "USB Audio" }, .. Enumerable.Range(1, 20).Select(i => new MicrophoneChoice("device-" + i, "Studio USB Audio Input " + i))];
            return Connected
                ? [new(null, DefaultAvailable ? L10n.Format("Microphone.DefaultDevice", DefaultName) : L10n.Get("Microphone.DefaultUnavailable"), DefaultAvailable) { DefaultDeviceName = DefaultAvailable ? DefaultName : null }, new("usb", "Studio USB Microphone"), new("airpods", "AirPods Pro")]
                : [];
        }
    }

    // The settings page's connection test (AppState.TestConnection) without a network: each test
    // stays in progress until a check finishes it.
    internal sealed class FakeConnection
    {
        TaskCompletionSource<ConnectionCheckResult>? pending;
        public List<(string Key, bool Streaming, bool Polish)> Calls { get; } = [];
        public Task<ConnectionCheckResult> Connect(string key, bool streaming, bool polish, CancellationToken cancellation)
        {
            Calls.Add((key, streaming, polish));
            pending = new TaskCompletionSource<ConnectionCheckResult>();
            return pending.Task.WaitAsync(cancellation);
        }
        public void Finish(Exception? error = null, ConnectionCheckResult? result = null)
        {
            if (error is null) pending!.SetResult(result ?? new(true)); else pending!.SetException(error);
        }
    }

    internal sealed class FakePermissions(PermissionState accessibility, PermissionState input, PermissionState microphone) : IPermissionProbe
    {
        public Dictionary<AppPermission, PermissionState> States { get; } = new()
        {
            [AppPermission.Accessibility] = accessibility, [AppPermission.InputMonitoring] = input, [AppPermission.Microphone] = microphone,
        };
        public List<AppPermission> Opened { get; } = [];
        public PermissionState State(AppPermission permission) => States[permission];
        public void Open(AppPermission permission) => Opened.Add(permission);
    }

    internal sealed class FakeDictation(bool idle) : IDictationBridge
    {
        public bool IsIdle { get; set; } = idle;
        public bool HasVolatileRetry { get; set; }
        public Task AudioRelease { get; set; } = Task.CompletedTask;
        public Task ClipboardRelease { get; set; } = Task.CompletedTask;
        public event Action? ActivityChanged;
        public List<Guid> Retried { get; } = [];
        public Task RetryHistoryAsync(Guid id) { Retried.Add(id); return Task.CompletedTask; }
        public void ForgetHistoryResultIfRemoved() { }
        public Task CancelAsync() => Task.CompletedTask;
        public Task WaitForAudioReleaseAsync() => AudioRelease;
        public Task WaitForClipboardReleaseAsync() => ClipboardRelease;
        public void ResetResult() { }
        public void Raise() => ActivityChanged?.Invoke();
    }

    internal sealed class FakeShortcuts : IShortcutListener
    {
        public Action<string>? Preview;
        public Action<ShortcutBinding?, string?>? Completed;
        public event Action<ShortcutActivation>? Activation { add { } remove { } }
        public event Action? SessionInactive { add { } remove { } }
        public event Action? Cancel { add { } remove { } }
        public event Action<string>? Diagnostic { add { } remove { } }
        public bool IsCapturing => Completed is not null;
        public bool Available => true;
        public bool Suspended { get; private set; }
        public string Binding { get; private set; } = ShortcutBinding.DefaultSetting;
        public string? Rejected { get; set; }
        public bool Set(string shortcut) { if (shortcut == Rejected) return false; Binding = shortcut; return true; }
        public void Suspend() => Suspended = true;
        public bool Resume() { Suspended = false; return true; }
        public void BeginCapture(Action<string> preview, Action<ShortcutBinding?, string?> completed) { Preview = preview; Completed = completed; }
        public void EndCapture() { Preview = null; Completed = null; }
        public void EnableCancel(bool enabled) { }
        public void Dispose() { }
    }

    internal sealed record Fixture(AppState State, FakeKeys Keys, FakePermissions Permissions, FakeShortcuts Shortcuts, List<FakeLevelSource> Sources, string SettingsPath,
        FakeDevices Devices, FakeConnection Connection)
    {
        public List<string> Copied { get; } = [];
        public List<string> OpenedUrls { get; } = [];
        public bool FailCopy { get; set; }
    }

    enum Data { Empty, Populated, Retry }

    static string isolated = "";
    static readonly List<Fixture> fixtures = [];

    static Fixture NewFixture(Data data = Data.Populated, bool busy = false, string? savedKey = "sample-key", FakePermissions? permissions = null)
    {
        string folder = Path.Combine(isolated, fixtures.Count.ToString("D2"));
        Directory.CreateDirectory(folder);
        var keys = new FakeKeys(savedKey);
        var shortcuts = new FakeShortcuts();
        var sources = new List<FakeLevelSource>();
        var devices = new FakeDevices();
        var connection = new FakeConnection();
        permissions ??= new FakePermissions(PermissionState.Granted, PermissionState.Granted, PermissionState.Granted);
        string settingsPath = Path.Combine(folder, "settings.json");
        Fixture? fixture = null;
        var state = new AppState(folder, ((App)Application.Current!).Themes, new Settings(), () => Now)
        {
            Platform = preview.Kind, WindowIcon = preview.WindowIcon,
            Keys = keys,
            Microphones = devices.List,
            LevelSource = id => { var source = new FakeLevelSource(0.3f, id); sources.Add(source); return source; },
            TestConnection = connection.Connect,
            // Without a probe (Windows) the settings page has no permission section; the fixture keeps its
            // fake for the permission guide's own behaviour check.
            Permissions = preview.PermissionGuide ? permissions : null,
            OpenExternalUrl = url => fixture!.OpenedUrls.Add(url),
            LoadSettings = () => File.Exists(settingsPath) ? JsonSerializer.Deserialize<Settings>(File.ReadAllText(settingsPath))! : new(),
            SaveSettings = (settings, key) =>
            {
                Settings.SaveWithKey(key, () =>
                {
                    if (failSaves) throw new IOException("Simulated write failure");
                    if (denySaves) throw new UnauthorizedAccessException("Simulated access denial");
                    File.WriteAllText(settingsPath, JsonSerializer.Serialize(settings));
                }, () => keys.Load(true), keys.Save);
            },
            Copy = (_, text) => { if (fixture!.FailCopy) return Task.FromException(new InvalidOperationException("Simulated clipboard busy")); fixture.Copied.Add(text); return Task.CompletedTask; },
            Hotkeys = shortcuts,
        };
        if (busy) state.Dictation = new FakeDictation(idle: false);
        state.ConnectionState = savedKey is null ? StandbyState.Unconfigured : StandbyState.Configured;
        Seed(state, data);
        fixture = new Fixture(state, keys, permissions, shortcuts, sources, settingsPath, devices, connection);
        fixtures.Add(fixture);
        return fixture;
    }

    static bool failSaves, denySaves;

    // The startup load of a corrupt history index (HistoryStore.LoadForRecording): the file stays,
    // the store is unavailable and the app keeps running.
    static Fixture Unavailable(Fixture fixture)
    {
        File.WriteAllText(Path.Combine(fixture.State.Folder, "history", "history.json"), "{broken");
        fixture.State.History.LoadForRecording();
        return fixture;
    }

    // Mixed-language sample text, as the Windows previews use, so every pack shows real glyphs.
    static void Seed(AppState state, Data data)
    {
        if (data == Data.Empty) { state.History.Load(); return; }
        state.Vocabulary.Add(["Verbic", "DashScope", "琢言", "百炼", "Avalonia", "PingFang SC", "Keychain", "SwiftUI"]);
        var history = new HistoryStore(Path.Combine(state.Folder, "history"), () => clock);
        history.Load();
        history.SetRetention(30);
        DateTimeOffset At(int days, int hour, int minute) => new DateTimeOffset(Now.Date.AddDays(-days).AddHours(hour).AddMinutes(minute));
        Guid Add(DateTimeOffset at) { clock = at; return history.Begin(); }
        history.Complete(Add(At(6, 16, 20)), "Release notes draft: the macOS build now follows the system appearance and keeps your dictionary in sync. 发布说明草稿：macOS 版跟随系统外观，词典自动同步。");
        history.Fail(Add(At(3, 11, 5)), "", "Sample provider diagnostic");
        history.Complete(Add(At(1, 18, 32)), "Please send the revised proposal to the team before Friday and copy Lin on the thread.");
        history.Complete(Add(At(0, 9, 41)), "明天上午十点和产品组过一下 Verbic 的 macOS 版本计划，记得带上权限引导页的截图。");
        if (data == Data.Retry)
        {
            var failed = Add(At(0, 10, 12));
            history.SaveAudio(failed, [0, 0]);
            history.Fail(failed, "", "Sample provider diagnostic");
        }
        clock = Now;
        state.History.Load();
        // Load turns an unfinished entry into a failure, so the in-progress one starts afterwards.
        state.History.Begin();
    }

    static DateTimeOffset clock = Now;

    // The previews' "now": a fixed local date and time, so captures and checks are the same at any
    // time and date and in any time zone (seeded entries are wall-clock times on that date). 10:00
    // sits between the seeded 09:41 and 10:12 entries, the order every earlier run before 10:12 had.
    // A Wednesday with no daylight-saving change in the week before it.
    static DateTimeOffset Now => new(new DateTime(2026, 10, 14, 10, 0, 0));

    // A completed entry dated daysAgo, written as Seed does through a second store over the same
    // folder; the fixture's store reloads it.
    static Guid AddEntry(Fixture fixture, int daysAgo, string text)
    {
        var history = new HistoryStore(Path.Combine(fixture.State.Folder, "history"), () => Now.AddDays(-daysAgo));
        history.Load();
        var id = history.Begin();
        history.Complete(id, text);
        fixture.State.History.Load();
        return id;
    }

    // Saved settings a check starts from (the save delegate is not involved).
    static void UseSettings(Fixture fixture, Func<Settings, Settings> change)
        => fixture.State.CommitSettings(change(fixture.State.Config), () => { });

    // The platform's "window lost activation" callback. Headless windows stay active when another
    // window activates, so the check raises the callback the platform would (Avalonia 12.1.5
    // keeps it internal; WPF used SettingsHarness.DeactivateForTest).
    static void Deactivate(Window window)
    {
        var callback = typeof(Avalonia.Platform.IWindowBaseImpl).GetProperty("Deactivated", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            ?.GetValue(window.PlatformImpl) as Action ?? throw new InvalidOperationException("Avalonia no longer exposes the deactivation callback");
        callback();
        Pump();
    }

    // What the system menu does before it shows a native menu (TrayMenu refreshes on it); the
    // exporter's bridge method is internal in Avalonia 12.1.5.
    static void RaiseOpening(NativeMenu menu)
    {
        var raise = typeof(INativeMenuExporterEventsImplBridge).GetMethod("RaiseOpening", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("Avalonia no longer exposes the menu opening bridge");
        raise.Invoke(menu, null);
        Pump();
    }

    // A click delivered by the system menu (the exporter's bridge).
    static void Click(NativeMenuItem item) => ((INativeMenuItemExporterEventsImplBridge)item).RaiseClicked();

    static void Pump()
    {
        Dispatcher.UIThread.RunJobs();
    }

    static bool UsesToken(IBrush? brush, Control scope, string token)
        => brush is ISolidColorBrush actual && scope.TryFindResource(token, scope.ActualThemeVariant, out var value)
            && value is ISolidColorBrush expected && actual.Color == expected.Color;
}
