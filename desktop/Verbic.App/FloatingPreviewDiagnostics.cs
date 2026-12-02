using System.IO;
using SkiaSharp;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace Verbic;

// Capsule and result-card states for --render-previews, plus the behaviour checks that the WPF
// client's OverlayDiagnostics.cs and ResultDiagnostics.cs ran (removed in convergence stage 3). Every window
// here is Offscreen: no timers that follow the pointer, no platform window calls, and clipboard
// writes go to a local delegate.
internal static partial class PreviewDiagnostics
{
    // Test transcripts per interface language (data, so they are not language-pack text).
    static readonly Dictionary<string, string> SampleText = new()
    {
        ["zh-Hans"] = "把想法说出来，文字自然就有了。\r\n\r\n自然说，清晰表达。让每一次开口，都成为清晰的文字。",
        ["zh-Hant"] = "把想法說出來，文字自然就有了。\r\n\r\n自然說，清晰表達。讓每一次開口，都成為清晰的文字。",
        ["en"] = "Say what you mean and the words take shape.\r\n\r\nSpeak naturally, write clearly. Every time you speak, it becomes clear text.",
    };

    static string Sample => SampleText.TryGetValue(L10n.CurrentLanguage, out var text) ? text : SampleText["en"];
    static string Partial => Sample.Trim().Split(['。', '.'])[0];
    static string Streaming => string.Join("\n", Enumerable.Repeat(Sample.Trim(), 4));
    static Task DiscardClipboard(string text) => Task.CompletedTask;

    static IEnumerable<PreviewTarget> FloatingTargets() =>
    [
        new("overlay-recording", () => Waveform(new Overlay(NoPlatformWindows) { Offscreen = true }, .16f), VerifyOverlay(OverlayState.Recording)),
        new("overlay-finishing", () => { var overlay = Waveform(new Overlay(NoPlatformWindows) { Offscreen = true }, .08f); overlay.RequestFinish(); return overlay; },
            VerifyOverlay(OverlayState.Recording, finishing: true)),
        new("overlay-cancelling", () => { var overlay = Waveform(new Overlay(NoPlatformWindows) { Offscreen = true }, .08f); overlay.RequestCancel(); return overlay; },
            VerifyOverlay(OverlayState.Recording, cancelling: true)),
        new("overlay-connecting", () => OverlayIn(OverlayState.Connecting), VerifyOverlay(OverlayState.Connecting)),
        new("overlay-processing-hint", () => OverlayIn(OverlayState.Finishing), (window, check) =>
        {
            var overlay = (Overlay)window;
            check(overlay.Status.Text == L10n.Get("Overlay.PreviousProcessing")
                && AutomationProperties.GetName(overlay.Capsule) == L10n.Get("Overlay.PreviousProcessing")
                && overlay.Height == Overlay.NormalHeight && overlay.Width is >= Overlay.NormalWidth and <= Overlay.MaxDynamicWidth
                && overlay.BusyCancelButton.IsEnabled && !overlay.ProcessingActivity.IsVisible,
                "processing shortcut hint and accessibility follow the current language without changing cancellation");
        }, window => ((Overlay)window).ShowProcessingHint()),
        new("overlay-transcribing", () => OverlayIn(OverlayState.Finishing), VerifyOverlay(OverlayState.Finishing)),
        new("overlay-retrying", () => OverlayIn(OverlayState.Retrying), VerifyOverlay(OverlayState.Retrying)),
        new("overlay-reconnecting", () => OverlayIn(OverlayState.Reconnecting), VerifyOverlay(OverlayState.Reconnecting)),
        new("overlay-no-sound", () => SilentOverlay(OverlayState.Recording), VerifyOverlay(OverlayState.Recording, noSound: true)),
        new("overlay-reconnecting-no-sound", () => SilentOverlay(OverlayState.Reconnecting), VerifyOverlay(OverlayState.Reconnecting, noSound: true)),
        // Result content is data captured in the language of the moment, so each pass sets it again.
        new("result", NewResult, VerifyResult(r => r.SetContent(Sample, L10n.Get("App.InputIncomplete")), "App.InputIncomplete")),
        new("result-copied", NewResult, (w,check)=>check(Find<TextBlock>(w,"CopyLabel").Text==L10n.Get("ResultWindow.Copied"),"copied card follows language"), w=> {var r=(ResultWindow)w; r.SetContent(Sample,L10n.Get("App.InputIncomplete"));r.Show();Run(r.CopyAsync());}),
        new("overlay-document", () => {var overlay=Waveform(new Overlay(NoPlatformWindows){Offscreen=true},.16f);overlay.Tag="document";return overlay;}, VerifyOverlay(OverlayState.Recording)),
        new("toast-audio-release-pending", NewResult, VerifyResult(r => r.SetContent("", L10n.Get("App.AudioReleasePending"), error: true,
            source: () => L10n.Get("App.AudioReleasePending")), null)),
        new("toast-audio-release-with-warning", NewResult, VerifyResult(r => r.SetContent("",
            L10n.Get("App.AudioReleasePending") + "\n\n" + L10n.Get("AudioDucking.RestoreFailed"), error: true), null)),
        new("result-audio-release-pending", NewResult, VerifyResult(r => r.SetContent(Partial, L10n.Get("App.AudioReleasePending"), error: true,
            source: () => L10n.Get("App.AudioReleasePending")), null)),
        new("toast-no-microphone", NewResult, VerifyResult(r => r.SetContent("", L10n.Get("App.NoMicrophone"), error: true), null)),
        new("toast-selected-microphone", NewResult, VerifyResult(r => r.SetContent("", L10n.Get("App.SelectedMicrophoneUnavailable"), error: true), null)),
        new("toast-permission-denied", NewResult, VerifyResult(r => r.SetContent("", L10n.Get(Windows ? "MicrophoneTestSession.AccessDenied" : "Mac.MicrophoneDenied"), error: true), null)),
        new("toast-unknown-microphone-error", NewResult, VerifyResult(r => r.SetContent("", Windows ? L10n.Get("App.MicrophoneError") + "Device could not start." : L10n.Format("Mac.MicrophoneStartFailed", -7), error: true), null)),
        new("result-startup-failure", () => new ResultWindow(NoPlatformWindows, DiscardClipboard) { Offscreen = true, PersistentError = true },
            VerifyResult(r => r.SetContent("", L10n.Get("App.StartupFailed"), error: true), null)),
        new("result-error", NewResult, VerifyResult(r => r.SetContent("", L10n.Get("App.RecordingGone"), error: true), null)),
        new("result-audio-unavailable", NewResult, VerifyResult(r => r.SetContent(Sample, L10n.Get("AudioDucking.Unavailable")), "AudioDucking.Unavailable")),
        new("result-key-held", NewResult, VerifyResult(r => r.SetContent(Sample, L10n.Get("DesktopInput.ShortcutHeld")), "DesktopInput.ShortcutHeld")),
        new("result-audio-restore-failed", NewResult, VerifyResult(r => r.SetContent(Sample, L10n.Get("AudioDucking.RestoreFailed")), "AudioDucking.RestoreFailed")),
        new("result-no-speech", NewResult, (w, check) =>
        {
            VerifyResult(r => r.SetContent("", L10n.Get("App.NoSpeech"), error: true), null)(w, check);
            check(!Find<Button>(w, "Retry").IsVisible, "no speech card has no retry action");
        }),
        new("result-retry", NewResult, VerifyResult(r => r.SetContent("", L10n.Get("App.ResultTimeout"), error: true, retry: true), null)),
        new("result-retry-copy", NewResult, (w, check) =>
        {
            VerifyResult(r => r.SetContent(Partial, L10n.Get("App.ResultTimeout"), error: true, retry: true), null)(w, check);
            var retry = Find<Button>(w, "Retry");
            var copy = Find<Button>(w, "Copy");
            var retrySurface = retry.GetVisualDescendants().OfType<Border>().First(b => b.Name == "Surface");
            var copySurface = copy.GetVisualDescendants().OfType<Border>().First(b => b.Name == "Surface");
            check(retry.IsVisible && copy.IsVisible && copy.IsEnabled && copy.Margin == new Thickness(8, 0, 0, 0)
                && Color(retrySurface) == "#FF181E29" && retrySurface.BorderBrush is ISolidColorBrush { Color: var border }
                && $"#{border.A:X2}{border.R:X2}{border.G:X2}{border.B:X2}" == "#FF334155" && retrySurface.BorderThickness == new Thickness(1)
                && Color(copySurface) == "#FF0F766E",
                "result-retry-copy: outlined secondary Retry and solid jade primary Copy coexist");
        }),
        new("result-partial", NewResult, VerifyResult(r => r.SetContent(Partial, L10n.Get("App.ResultTimeout"), error: true, retry: true), null)),
        new("result-streaming", NewResult, VerifyResult(r => r.SetStreamingContent(Streaming), "ResultWindow.Streaming")),
        new("result-long", NewResult, VerifyResult(r => r.SetContent(string.Join("\n\n", Enumerable.Repeat(Sample, 200)), L10n.Get("App.CurrentResult")), "App.CurrentResult")),
    ];

    static Window NewResult() => new ResultWindow(NoPlatformWindows, DiscardClipboard) { Offscreen = true };

    static Overlay OverlayIn(OverlayState state)
    {
        var overlay = new Overlay(NoPlatformWindows) { Offscreen = true };
        overlay.SetState(state);
        return overlay;
    }

    static Overlay Waveform(Overlay overlay, float level)
    {
        overlay.SetState(OverlayState.Recording);
        overlay.Meter(level);
        for (int i = 0; i < 9; i++) overlay.AdvanceWaveform();
        return overlay;
    }

    static Overlay SilentOverlay(OverlayState state)
    {
        var overlay = OverlayIn(state);
        overlay.SetMicrophoneWarning(true);
        return overlay;
    }

    static Action<Window, Action<bool, string>> VerifyOverlay(OverlayState state, bool finishing = false, bool cancelling = false, bool noSound = false) => (window, check) =>
    {
        string status = L10n.Get(state switch
        {
            OverlayState.Recording => "Overlay.Listening", OverlayState.Connecting => "Overlay.Connecting",
            OverlayState.Reconnecting => "Overlay.Reconnecting", OverlayState.Finishing => "Overlay.Finishing", _ => "Overlay.Retrying",
        });
        var reconnectFinish = Find<Button>(window, "ReconnectFinishButton");
        var cancel = Find<Button>(window, "CancelButton");
        var finish = Find<Button>(window, "FinishButton");
        if (cancelling) status = L10n.Get("Overlay.Cancelling");
        string accessible = noSound ? L10n.Format("Overlay.NoSoundStatus", status, L10n.Get("Overlay.NoSound")) : status;
        check(Find<TextBlock>(window, "Status").Text == status && AutomationProperties.GetName(Find<Border>(window, "Capsule")) == accessible
            && ToolTip.GetTip(cancel) as string == L10n.Get("Overlay.CancelHint") && ToolTip.GetTip(finish) as string == L10n.Get("Overlay.FinishHint")
            && AutomationProperties.GetName(Find<Button>(window, "BusyCancelButton")) == L10n.Get("Overlay.CancelRecognition")
            && ToolTip.GetTip(reconnectFinish) as string == L10n.Get("Overlay.FinishHint") && AutomationProperties.GetName(reconnectFinish) == L10n.Get("Overlay.Finish"),
            $"overlay {state}: status, tooltips and accessible names refresh");
        check(Find<CapsuleActivity>(window, "ConnectingActivity").IsVisible == (state == OverlayState.Connecting && !cancelling)
            && Find<CapsuleActivity>(window, "ProcessingActivity").IsVisible == (!cancelling && state is OverlayState.Finishing or OverlayState.Retrying),
            $"overlay {state}: connecting dots and processing ribbon remain visible in static frames");
        if (cancelling) check(status.EndsWith('…') && Find<TextBlock>(window, "Status").Padding.Right >= 3,
            "overlay: cancellation uses a complete ellipsis glyph with drawing room");
        bool expanded = state == OverlayState.Reconnecting && noSound && !cancelling;
        check(reconnectFinish.IsVisible == (state == OverlayState.Reconnecting && !cancelling)
            && (expanded ? window.Width > Overlay.NormalWidth && window.Width <= Overlay.MaxDynamicWidth : window.Width == Overlay.NormalWidth)
            && window.Height == Overlay.NormalHeight,
            $"overlay {state}: finish while reconnecting only, in a {window.Width} DIP window");
        check(Find<Grid>(window, "RecordingControls").IsVisible == (state == OverlayState.Recording && !cancelling)
            && finish.IsEnabled == !(finishing || cancelling) && cancel.IsEnabled == !cancelling,
            $"overlay {state}{(finishing ? " finishing" : cancelling ? " cancelling" : "")}: language change keeps button state");
        var warning = Find<TextBlock>(window, state == OverlayState.Reconnecting ? "ReconnectMicrophoneWarning" : "MicrophoneWarning");
        check(warning.IsVisible == noSound && warning.Text == L10n.Get("Overlay.NoSound"),
            $"overlay {state}: sound warning and its translation refresh together");
    };

    static Action<Window, Action<bool, string>> VerifyResult(Action<ResultWindow> present, string? titleKey) => (window, check) =>
    {
        var result = (ResultWindow)window;
        present(result);
        Dispatcher.UIThread.RunJobs();
        check(window.Title == L10n.Get("ResultWindow.Title") && (titleKey is null ? !Find<StackPanel>(window, "TitleGroup").IsVisible : Find<TextBlock>(window, "TitleText").Text == L10n.Get(titleKey))
            && Find<TextBlock>(window, "CopyLabel").Text == L10n.Get("MainWindow.Copy")
            && Find<Button>(window, "Retry").Content as string == L10n.Get("MainWindow.Retry"),
            $"result {titleKey}: title and buttons refresh");
        double height = window.Height, measured = result.MeasureContent().Height;
        if (result.IsToast)
        {
            check(result.Toast.Bounds.Width >= 244 && result.Toast.Bounds.Width <= 436 && window.Width == result.Toast.Bounds.Width + 24 && height == measured,
                $"toast: fits content within the capsule width limits ({result.Toast.Bounds.Size})");
            check(result.ToastText.Text == result.Reason.Text && !result.Card.IsVisible && result.Toast.IsVisible,
                "toast: shows the localized reason without card actions");
            double textTop = result.ToastText.TranslatePoint(default, result.Toast)!.Value.Y;
            double dotCenter = result.ToastDot.TranslatePoint(new Point(3, 3), result.Toast)!.Value.Y;
            double closeCenter = result.ToastClose.TranslatePoint(new Point(12, 12), result.Toast)!.Value.Y;
            check(Math.Abs(dotCenter - (textTop + 8)) <= 1 && Math.Abs(closeCenter - dotCenter) <= 1,
                "toast: dot and close align with the first text line");
        }
        else check(window.Width == 424 && result.Card.Bounds.Width == 360 && height == measured,
            $"result {titleKey}: window fits the unchanged 360 DIP card (height {height}, content {measured})");
    };

    // Behaviour checks translated from OverlayDiagnostics.cs and ResultDiagnostics.cs, driven by
    // headless input only. Hover and pressed captures go to states/.
    static void FloatingChecks(string folder, Action<bool, string> check, Action<Window, string, string> capture)
    {
        L10n.SetLanguage("zh-Hans");
        // Counts the calls into each of the platform's floating-window ports; offscreen windows make none.
        int applies = 0, pointers = 0;
        var platform = new FloatingWindowPorts(_ => applies++, () => { pointers++; return null; });
        var overlay = new Overlay(platform) { Offscreen = true };
        var result = new ResultWindow(platform, text => { copied = text; return Task.CompletedTask; }) { Offscreen = true };
        try
        {
            overlay.Show(); result.Show();
            OverlayChecks(overlay, check, capture);
            ProcessingHintChecks(check);
            ResultChecks(result, check, capture);
            // The presenting entries are the ones that call the ports; offscreen they must not.
            overlay.Present(OverlayState.Recording); overlay.PositionAtCursorDisplay();
            result.Present(Sample, L10n.Get("DesktopInput.CopyToUse")); result.PresentStreaming(Streaming); result.PositionAtCursorDisplay(force: true);
            check(applies == 0 && pointers == 0, "offscreen windows never reach the native window layer");
        }
        finally { overlay.Close(); result.Close(); }
        // The same entries outside the previews do reach the ports, so the count above can fail: each
        // Present and PresentStreaming of a hidden window applies the platform behaviour exactly once, and
        // the card reads the pointer to follow its display.
        var liveOverlay = new Overlay(platform);
        var liveResult = new ResultWindow(platform, DiscardClipboard);
        var liveStream = new ResultWindow(platform, DiscardClipboard);
        try
        {
            List<double> opacity = [];
            liveOverlay.Capsule.PropertyChanged += (_, e) =>
            {
                if (e.Property == Visual.OpacityProperty) opacity.Add(liveOverlay.Capsule.Opacity);
            };
            liveOverlay.Present(OverlayState.Recording);
            int overlayApplies = applies, overlayPointers = pointers;
            liveResult.Present(Sample, L10n.Get("DesktopInput.CopyToUse"));
            int resultApplies = applies - overlayApplies, resultPointers = pointers - overlayPointers;
            liveStream.PresentStreaming(Streaming);
            int streamApplies = applies - overlayApplies - resultApplies;
            check(overlayApplies == 1 && overlayPointers >= 1 && resultApplies == 1 && resultPointers >= 1 && streamApplies == 1,
                $"outside the previews, the capsule's Present, the card's Present and PresentStreaming each apply the platform window behaviour once ({overlayApplies}, {resultApplies}, {streamApplies}; pointer reads {resultPointers})");
            Wait(500, () => liveOverlay.Capsule.Opacity == 1);
            check(opacity.SequenceEqual(opacity.Order()) && opacity.LastOrDefault() == 1,
                "capsule fade-in reaches full opacity without returning to its start");
            liveOverlay.Retire();
            check(!liveOverlay.Active, "a retiring capsule immediately stops accepting input");
            Wait(250, () => liveOverlay.Capsule.Opacity is > 0 and < 1);
            check(liveOverlay.IsVisible && liveOverlay.Capsule.Opacity is > 0 and < 1,
                "retired capsule fades on screen after input is disabled");
            liveOverlay.Present(OverlayState.Recording);
            liveStream.Retire();
            liveStream.Present(Sample, "", continuesPreview: true);
            check(liveStream.Lift == 58, "the result keeps the preview baseline after recording cleanup");
            Wait(300, () => !liveOverlay.IsVisible || !liveStream.IsVisible);
            check(liveOverlay.Active && liveStream.IsVisible, "a previous fade cannot hide the next presentation");
            opacity.Clear();
            liveOverlay.Retire();
            Wait(500, () => !liveOverlay.IsVisible);
            check(!liveOverlay.IsVisible && opacity.SequenceEqual(opacity.OrderDescending()) && opacity.Contains(0),
                "capsule fade-out reaches zero without flashing before hide");
            liveStream.ResetForRecording();
            liveStream.Present(Sample, "");
            check(liveStream.Lift == 0, "a new recording starts at the capsule baseline");
        }
        finally { liveOverlay.Close(); liveResult.Close(); liveStream.Close(); }
        bool reduced = false;
        var motion = new Overlay(new FloatingWindowPorts(_ => { }, () => null, ReduceMotion: () => reduced)) { Offscreen = true };
        try
        {
            byte[] Frame()
            {
                Pump();
                using var bitmap = RenderTransparentWindow(motion, 2);
                using var bytes = new MemoryStream(); bitmap.Save(bytes, Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default);
                return bytes.ToArray();
            }
            motion.Show(); motion.SetState(OverlayState.Connecting);
            motion.AdvanceActivity(.2); var first = Frame();
            motion.AdvanceActivity(.7);
            check(!first.SequenceEqual(Frame()), "connecting dots visibly breathe when motion is allowed");
            reduced = true; motion.AdvanceActivity(.9); first = Frame(); motion.AdvanceActivity(.1);
            check(first.SequenceEqual(Frame()), "connecting dots stay visually static when reduced motion changes");
            motion.SetState(OverlayState.Finishing); motion.AdvanceActivity(.8); first = Frame(); motion.AdvanceActivity(.2);
            check(motion.ProcessingActivity.IsVisible && first.SequenceEqual(Frame()), "processing ribbon stays visible and static with reduced motion");
            reduced = false; motion.AdvanceActivity(.6);
            check(!first.SequenceEqual(Frame()), "processing ribbon visibly flows when the system allows motion again");
        }
        finally { motion.Close(); }
        ToastChecks(check, capture);
        ClipboardFailureChecks(check);
    }

    // Opening, recognition, retry/history and audio warnings can all arrive without text or a retry.
    static void ToastWrappingChecks(ResultWindow toast, Action<bool, string> check)
    {
        string[] keys = [
            "App.AudioReleasePending", "App.NoMicrophone", "App.SelectedMicrophoneUnavailable",
            "MicrophoneTestSession.AccessDenied", "MicrophoneTestSession.Disconnected", "Mac.MicrophoneDenied",
            "App.UploadBacklog", "App.ConnectionTimeout", "App.ResultTimeout", "App.NoSpeech",
            "App.RecordingGone", "App.RecordingUnavailable", "App.RetryUnavailable", "App.EmptyRecording",
            "Recognition.ConnectionClosed", "Recognition.TaskNotStarted", "Recognition.TaskEndedEarly",
            "Recognition.InvalidAudio", "Recognition.InvalidResponse", "Recognition.RequestFailed",
            "AudioDucking.Unavailable", "AudioDucking.RestoreFailed", "HistoryStore.EntryGone",
            "HistoryStore.RetryNotNeeded", "HistoryStore.Unavailable", "HistoryStore.MaintenanceFailed"
        ];
        foreach (var language in L10n.Languages)
        {
            L10n.SetLanguage(language.Culture);
            var messages = keys.Select(L10n.Get).Concat([
                L10n.Get("App.MicrophoneError") + L10n.Get("Microphone.UnsupportedChannels"),
                L10n.Get("App.MicrophoneError") + "Device could not start.",
                L10n.Get("App.HistoryOperationFailed") + "Access to the history file was denied.",
                L10n.Format("Mac.MicrophoneStartFailed", -7), L10n.Format("Mac.KeychainFailed", -50),
                L10n.Format("Recognition.HttpError", 503), "AccessDenied：The requested model is unavailable for this account."
            ]);
            foreach (var message in messages)
            {
                toast.SetContent("", message, error: true);
                Pump();
                var lines = toast.ToastText.TextLayout.TextLines;
                string[] rendered = lines.Select(l => string.Concat(l.TextRuns.Select(r => r.Text.ToString())).Trim()).ToArray();
                bool balanced = lines.Count == 1 || (lines.Min(l => l.Width) >= .65 * lines.Max(l => l.Width)
                    && rendered[^1].Count(char.IsLetterOrDigit) > 2
                    && (language.Culture != "en" || rendered[^1].Contains(' ')));
                bool complete = message.Where(c => !char.IsWhiteSpace(c)).SequenceEqual(
                    string.Concat(rendered).Where(c => !char.IsWhiteSpace(c)));
                check(complete && balanced, $"toast wrapping ({language.Culture}): {string.Join(" / ", rendered)}");
            }
        }
        L10n.SetLanguage("zh-Hans");
    }

    static void ToastChecks(Action<bool, string> check, Action<Window, string, string> capture)
    {
        var toast = (ResultWindow)NewResult();
        try
        {
            toast.Show();
            ToastWrappingChecks(toast, check);
            toast.Present("", L10n.Get("App.AudioReleasePending"), error: true, source: () => L10n.Get("App.AudioReleasePending"));
            foreach (string language in new[] { "en", "zh-Hant", "zh-Hans" })
            {
                L10n.SetLanguage(language); Pump();
                check(toast.ToastText.Text == L10n.Get("App.AudioReleasePending")
                    && AutomationProperties.GetHelpText(toast.Root) == L10n.Get("App.AudioReleasePending"),
                    "audio release warning updates visible text and accessibility when language changes: " + language);
            }
            toast.SetContent("retained transcript", L10n.Get("App.AudioReleasePending"), error: true, source: () => L10n.Get("App.AudioReleasePending"));
            L10n.SetLanguage("en"); Pump();
            check(toast.Reason.Text == L10n.Get("App.AudioReleasePending") && toast.Result.Text == "retained transcript",
                "audio release warning translates without translating the retained transcript");
            L10n.SetLanguage("zh-Hans"); Pump();
            toast.Present("", "失败", error: true);
            Pump();
            check(toast.IsToast && toast.Toast.Bounds.Height == 40 && toast.Toast.Bounds.Width == 244,
                "toast: short message hugs content with the capsule's 40 DIP height");
            Wait(4700, () => toast.Dismissed);
            check(toast.IsVisible && toast.Root.Opacity == 1, "toast: stays fully visible before five seconds");
            Wait(1000, () => toast.Dismissed);
            check(toast.Dismissed && !toast.IsVisible, "toast: hides automatically after five seconds and a short fade");

            L10n.SetLanguage("en"); Pump();
            toast.Present("", L10n.Get(Windows ? "MicrophoneTestSession.AccessDenied" : "Mac.MicrophoneDenied"), error: true);
            Pump();
            check(toast.ToastText.TextLayout.TextLines.Count == 2, "toast: permission guidance wraps to two lines");
            Wait(7700, () => toast.Dismissed);
            check(toast.IsVisible && toast.Root.Opacity == 1, "toast: two-line guidance stays fully visible before eight seconds");
            Wait(1000, () => toast.Dismissed);
            check(toast.Dismissed && !toast.IsVisible, "toast: two-line guidance hides after eight seconds and a short fade");
            L10n.SetLanguage("zh-Hans"); Pump();

            toast.Present("", L10n.Get("App.NoMicrophone"), error: true);
            toast.SetRenderScaling(2); Pump();
            toast.MouseMove(Center(toast.ToastClose, toast)); Pump();
            check(toast.Toast.IsPointerOver && toast.ToastClose.IsPointerOver, "toast: headless pointer reaches the close button at capture scale");
            capture(toast, "toast", "states/zh-Hans-toast-close-hover@2x.png");
            Wait(5400, () => toast.Dismissed);
            check(toast.IsVisible && toast.Root.Opacity == 1, "toast: hovering pauses dismissal beyond five seconds");
            toast.MouseDown(Center(toast.ToastClose, toast), MouseButton.Left); Pump();
            capture(toast, "toast", "states/zh-Hans-toast-close-pressed@2x.png");
            toast.MouseMove(new Point(1, 1)); toast.MouseUp(new Point(1, 1), MouseButton.Left); Pump();
            Wait(1700, () => toast.Dismissed);
            check(toast.IsVisible && toast.Root.Opacity == 1, "toast: moving away grants two seconds");
            Wait(800, () => toast.Dismissed);
            check(toast.Dismissed, "toast: fades out two seconds after the pointer leaves");

            toast.Present("", L10n.Get("App.NoSpeech"), error: true); Pump();
            Click(toast, toast.ToastClose);
            check(toast.Dismissed && !toast.IsVisible, "toast: close dismisses immediately");
            toast.Present("", L10n.Get("App.NoMicrophone"), error: true);
            toast.Present("", L10n.Get("App.ResultTimeout"), error: true, retry: true);
            Wait(5400, () => toast.Dismissed);
            check(toast.IsVisible && !toast.IsToast && toast.Root.Opacity == 1, "retry card: replacing a toast cancels automatic dismissal");
            toast.PersistentError = true;
            toast.Present("", L10n.Get("App.StartupFailed"), error: true);
            Wait(5400, () => toast.Dismissed);
            check(toast.IsVisible && !toast.IsToast, "startup failure: remains a persistent card");
        }
        finally { toast.Close(); }
    }

    static string copied = "";

    static void OverlayChecks(Overlay overlay, Action<bool, string> check, Action<Window, string, string> capture)
    {
        var cancel = Find<Button>(overlay, "CancelButton");
        var finish = Find<Button>(overlay, "FinishButton");
        var busyCancel = Find<Button>(overlay, "BusyCancelButton");
        var capsule = Find<Border>(overlay, "Capsule");
        var bars = Find<StackPanel>(overlay, "Waveform").Children.OfType<Border>().ToArray();
        int finished = 0, cancelled = 0;
        overlay.FinishRequested += () => finished++;
        overlay.CancelRequested += () => cancelled++;

        check(overlay.Width == 268 && overlay.Height == 64 && overlay.WindowDecorations == WindowDecorations.None && overlay.Topmost
            && !overlay.ShowActivated && !overlay.ShowInTaskbar && !overlay.CanResize
            && overlay.TransparencyLevelHint.SequenceEqual([WindowTransparencyLevel.Transparent]),
            "overlay: 268x64 transparent topmost window without decorations, activation or taskbar entry");
        overlay.SetState(OverlayState.Recording);
        Dispatcher.UIThread.RunJobs();
        check(capsule.Bounds.Width == 244 && capsule.Bounds.Height == 40, $"overlay: visible capsule is 244x40 ({capsule.Bounds.Size})");
        using (var bitmap = RenderTransparentWindow(overlay, 2))
        using (var bytes = new MemoryStream())
        {
            bitmap.Save(bytes, Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default); bytes.Position = 0;
            using var image = SKBitmap.Decode(bytes);
            check(image.GetPixel(image.Width / 2, (int)(capsule.Bounds.Bottom * 2) + 4).Alpha > 0,
                "capsule shadow is drawn outside the body, visible over a white document");
            check(Enumerable.Range(0, image.Width).All(x => image.GetPixel(x, 0).Alpha == 0 && image.GetPixel(x, image.Height - 1).Alpha == 0)
                && Enumerable.Range(0, image.Height).All(y => image.GetPixel(0, y).Alpha == 0 && image.GetPixel(image.Width - 1, y).Alpha == 0),
                "capsule shadow fades to transparent before every window edge");
        }
        check(finish.Bounds.Width == 24 && finish.Bounds.Height == 24 && !finish.Focusable && !cancel.Focusable && !busyCancel.Focusable,
            "overlay: buttons have the full 24 DIP hit area and never take keyboard focus");
        check(bars.Length == 18 && Find<StackPanel>(overlay, "Waveform").Bounds.Width == 105, "overlay: eighteen bars fill the 105 DIP waveform");

        // Real headless clicks reach the button, like WPF's routed Click.
        Click(overlay, finish); Click(overlay, finish);
        check(finished == 1, "overlay: finish dispatches once until the state changes");
        overlay.SetState(OverlayState.Recording);
        Click(overlay, cancel); Click(overlay, cancel); Click(overlay, finish);
        check(cancelled == 1 && finished == 1, "overlay: cancel dispatches once and blocks finish");
        foreach (var state in new[] { OverlayState.Connecting, OverlayState.Retrying, OverlayState.Finishing })
        {
            overlay.SetState(state); int previous = cancelled;
            overlay.RequestFinish(); Click(overlay, busyCancel); Click(overlay, busyCancel);
            check(finished == 1 && cancelled == previous + 1, $"overlay {state}: allows only cancel");
        }

        // Reconnecting keeps recording: Finish stays next to Cancel (Windows OverlayDiagnostics).
        var reconnectFinish = Find<Button>(overlay, "ReconnectFinishButton");
        overlay.SetState(OverlayState.Reconnecting);
        Dispatcher.UIThread.RunJobs();
        check(reconnectFinish.IsVisible && overlay.Width == 268 && capsule.Bounds.Width == 244 && reconnectFinish.Bounds.Width == 24 && !reconnectFinish.Focusable,
            $"overlay reconnecting: keeps the recording finish action in a 244 DIP capsule ({capsule.Bounds.Size})");
        Click(overlay, reconnectFinish); Click(overlay, reconnectFinish);
        check(finished == 2 && !reconnectFinish.IsEnabled, "overlay reconnecting: finishes once without cancelling audio");
        overlay.SetState(OverlayState.Reconnecting);
        int beforeCancel = cancelled;
        Click(overlay, busyCancel); Click(overlay, reconnectFinish);
        check(cancelled == beforeCancel + 1 && finished == 2, "overlay reconnecting: cancel blocks finish");
        overlay.SetState(OverlayState.Recording);
        Dispatcher.UIThread.RunJobs();
        check(overlay.Width == 268 && !reconnectFinish.IsVisible && capsule.Bounds.Width == 244, "overlay: reconnected recording keeps the same 268 DIP window");

        overlay.SetMicrophoneWarning(true);
        Dispatcher.UIThread.RunJobs();
        check(overlay.Width == 268 && overlay.Height == 64 && finish.IsEnabled && cancel.IsEnabled && bars.Length == 18,
            "overlay: no-sound warning keeps the fixed width and keeps recording actions and waveform");
        overlay.RequestFinish();
        overlay.SetMicrophoneWarning(false);
        check(finished == 3 && !finish.IsEnabled && overlay.Width == 268,
            "overlay: sound recovery does not re-enable a finish action already in progress");
        overlay.SetState(OverlayState.Reconnecting);
        overlay.SetMicrophoneWarning(true);
        Dispatcher.UIThread.RunJobs();
        var workArea = new PixelRect(0, 0, 1920, 1040);
        var centered = FloatingPlacement.Capsule(workArea, 1.0, new Size(overlay.Width, overlay.Height));
        check(overlay.ReconnectMicrophoneWarning.IsVisible && overlay.Status.Text == L10n.Get("Overlay.Reconnecting")
            && overlay.Width > Overlay.NormalWidth && overlay.Width <= Overlay.MaxDynamicWidth
            && centered.X == (int)Math.Round((workArea.Width - overlay.Width) / 2),
            $"overlay: combined reconnecting + no-sound expands cleanly ({overlay.Width} DIP) and stays centred");
        overlay.SetState(OverlayState.Recording);
        Dispatcher.UIThread.RunJobs();
        check(overlay.MicrophoneWarning.IsVisible && !overlay.ReconnectMicrophoneWarning.IsVisible && overlay.Width == Overlay.NormalWidth,
            "overlay: connection recovery keeps an outstanding sound warning and restores the compact 268 DIP width");
        overlay.SetMicrophoneWarning(false);

        overlay.SetState(OverlayState.Recording);
        Dispatcher.UIThread.RunJobs();
        overlay.Meter(.16f);
        for (int i = 0; i < 9; i++) overlay.AdvanceWaveform();
        check(bars.Max(b => b.Height) > 12 && bars.All(b => b.Height >= 2 && b.Height <= 24), "overlay: real level drives a bounded waveform");
        check(bars[8].Height == bars[9].Height && bars[8].Height >= bars[0].Height, "overlay: waveform spreads symmetrically from the centre");
        overlay.Meter(0);
        for (int i = 0; i < 9; i++) overlay.AdvanceWaveform();
        check(bars.All(b => Math.Abs(b.Height - 2) < .01), "overlay: silence settles without fabricated activity");

        // Feedback opacities of WPF RecordingButton: hover 0.15, pressed 0.28, disabled 0 with the button at 0.4.
        overlay.Meter(.16f);
        for (int i = 0; i < 9; i++) overlay.AdvanceWaveform();
        var feedback = finish.GetVisualDescendants().OfType<Avalonia.Controls.Shapes.Ellipse>().Single(e => e.Name == "Feedback");
        var center = Center(finish, overlay);
        overlay.MouseMove(new Point(1, 1));
        Dispatcher.UIThread.RunJobs();
        check(feedback.Opacity == 0, "overlay: button feedback hidden at rest");
        overlay.MouseMove(center);
        Dispatcher.UIThread.RunJobs();
        check(feedback.Opacity == 0.15, "overlay: button hover feedback is 0.15");
        capture(overlay, "overlay", "states/zh-Hans-overlay-finish-hover@2x.png");
        overlay.MouseDown(center, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
        check(feedback.Opacity == 0.28, "overlay: button pressed feedback is 0.28");
        capture(overlay, "overlay", "states/zh-Hans-overlay-finish-pressed@2x.png");
        overlay.MouseMove(new Point(1, 1));
        overlay.MouseUp(new Point(1, 1), MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
        finish.IsEnabled = false;
        Dispatcher.UIThread.RunJobs();
        check(feedback.Opacity == 0 && finish.Opacity == 0.4, "overlay: disabled button is 0.4 without feedback");
        overlay.SetState(OverlayState.Recording);
        check(finish.IsEnabled && cancel.IsEnabled && bars.All(b => b.Height == 2), "overlay: new state re-enables buttons and resets the waveform");
    }

    sealed class HintClock : TimeProvider
    {
        internal TimeSpan Elapsed;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Elapsed.Ticks;
    }

    static void ProcessingHintChecks(Action<bool, string> check)
    {
        var clock = new HintClock();
        var overlay = new Overlay(NoPlatformWindows) { Offscreen = true, HintClock = clock };
        try
        {
            overlay.SetState(OverlayState.Finishing); overlay.Show(); overlay.ShowProcessingHint();
            foreach (string language in new[] { "en", "zh-Hant", "zh-Hans" })
            {
                L10n.SetLanguage(language);
                check(overlay.Status.Text == L10n.Get("Overlay.PreviousProcessing")
                    && AutomationProperties.GetName(overlay.Capsule) == L10n.Get("Overlay.PreviousProcessing"),
                    language + ": active processing hint and accessible name refresh in place");
            }
            clock.Elapsed = TimeSpan.FromSeconds(3); overlay.ShowProcessingHint();
            clock.Elapsed = TimeSpan.FromSeconds(4); overlay.ExpireProcessingHint();
            check(overlay.Status.Text == L10n.Get("Overlay.PreviousProcessing"), "repeated processing shortcut restarts the four-second reading time");
            clock.Elapsed = TimeSpan.FromSeconds(7); overlay.ExpireProcessingHint();
            check(overlay.Status.Text == L10n.Get("Overlay.Finishing") && overlay.Width == 268 && overlay.BusyCancelButton.IsEnabled,
                "hint expiry restores actual processing state and normal capsule dimensions");
            overlay.ShowProcessingHint(); overlay.RequestCancel();
            check(overlay.Status.Text == L10n.Get("Overlay.Cancelling") && !overlay.BusyCancelButton.IsVisible,
                "cancel clears feedback immediately without re-enabling cancellation");
            overlay.SetState(OverlayState.Finishing); overlay.ShowProcessingHint(); overlay.SetState(OverlayState.Recording);
            clock.Elapsed = TimeSpan.FromSeconds(20); overlay.ExpireProcessingHint();
            check(overlay.Status.Text == L10n.Get("Overlay.Listening") && overlay.Width == 268, "old hint expiry cannot overwrite a new recording");
            overlay.SetState(OverlayState.Finishing); overlay.ShowProcessingHint(); overlay.Hide();
            check(overlay.Status.Text == L10n.Get("Overlay.Finishing"), "hiding the completed operation clears its hint immediately");
        }
        finally { overlay.Close(); L10n.SetLanguage("zh-Hans"); }
    }

    static void ResultChecks(ResultWindow window, Action<bool, string> check, Action<Window, string, string> capture)
    {
        var copy = Find<Button>(window, "Copy");
        var retry = Find<Button>(window, "Retry");
        var close = Find<Button>(window, "CloseButton");
        var label = Find<TextBlock>(window, "CopyLabel");
        var reason = Find<TextBlock>(window, "Reason");
        var card = Find<Border>(window, "Card");
        var title = Find<StackPanel>(window, "TitleGroup");
        var preview = Find<Grid>(window, "ResultPreview");
        void CheckHeader(string state)
        {
            Dispatcher.UIThread.RunJobs();
            var headerContent = title.IsVisible ? (Control)title : Find<ScrollViewer>(window, "ReasonScroll");
            double left = headerContent.TranslatePoint(default, card)!.Value.X;
            double right = headerContent.TranslatePoint(new Point(headerContent.Bounds.Width, 0), card)!.Value.X;
            double closeLeft = close.TranslatePoint(default, card)!.Value.X;
            check(Math.Abs(left - 17) <= .5 && closeLeft - right >= 8,
                $"result {state}: header left aligned with a safe close gap (left={left}, gap={closeLeft - right})");
        }

        check(window.WindowDecorations == WindowDecorations.None && window.Topmost && !window.ShowActivated && !window.ShowInTaskbar && !window.CanResize
            && window.TransparencyLevelHint.SequenceEqual([WindowTransparencyLevel.Transparent]),
            "result: transparent topmost window without decorations, activation or taskbar entry");
        string sample = "  " + SampleText["zh-Hans"] + "  ";
        window.SetContent(sample, L10n.Get("DesktopInput.CopyToUse"));
        Dispatcher.UIThread.RunJobs();
        var size = window.MeasureContent();
        CheckHeader("normal");
        check(Find<TextBlock>(window, "Result").Text == sample.Trim() && window.Result.TextWrapping == TextWrapping.Wrap,
            "result shows complete paragraphs and preserves whitespace inside the transcript");
        check(card.Bounds.Width == 360 && size.Width == 424 && size.Height == card.Bounds.Height + 56,
            $"result wraps within the card and retains its shadow margins ({size}, card {card.Bounds.Size})");
        foreach (var area in new[] { new Rect(0, 25, 1512, 919), new Rect(-1920, 100, 1920, 1040), new Rect(0, 0, 1280, 720) })
        {
            var position = FloatingPlacement.Card(new PixelRect((int)area.X, (int)area.Y, (int)area.Width, (int)area.Height), 1, size);
            check(Math.Abs(position.X + size.Width / 2 - (area.Left + area.Width / 2)) <= .5 &&
                Math.Abs(position.Y + size.Height - 24 - (area.Bottom - 26)) <= .5, "result: centred 26 DIP above the work area " + area);
        }
        check(!copy.Focusable && !retry.Focusable && !close.Focusable, "result: buttons never take keyboard focus");

        // Obsidian glass floating buttons: primary jade Copy, obsidian-outlined secondary Retry, quiet Close.
        foreach (var button in new[] { copy, retry, close })
        {
            if (button == retry) window.SetContent("", L10n.Get("App.ResultTimeout"), error: true, retry: true);
            else window.SetContent(sample, L10n.Get("DesktopInput.CopyToUse"));
            Dispatcher.UIThread.RunJobs();
            var surface = button.GetVisualDescendants().OfType<Border>().First(b => b.Name == "Surface");
            string name = button.Name!.ToLowerInvariant();
            string restColor = button == close ? "#00FFFFFF" : button == retry ? "#FF181E29" : "#FF0F766E";
            string hoverColor = button == close ? "#29FFFFFF" : button == retry ? "#FF242C3A" : "#FF0D9488";
            string pressedColor = button == close ? "#40FFFFFF" : button == retry ? "#FF2E3848" : "#FF115E59";
            check(Color(surface) == restColor && (button != retry || surface.BorderThickness == new Thickness(1)),
                $"result {name}: normal colour {Color(surface)}");
            // The 0.2 s hover fade is declared in the template; headless transitions advance on a
            // render clock that does not track wall time, so the end colour is checked without it.
            check(surface.Transitions is [BrushTransition { Duration.TotalMilliseconds: 200 } fade] && fade.Property == Border.BackgroundProperty,
                $"result {name}: hover fades over 0.2 s");
            surface.Transitions = null;
            var center = Center(button, window);
            window.MouseMove(center);
            Dispatcher.UIThread.RunJobs();
            check(Color(surface) == hoverColor, $"result {name}: hover colour {Color(surface)}");
            capture(window, "result", $"states/zh-Hans-result-{name}-hover@2x.png");
            window.MouseDown(center, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
            check(Color(surface) == pressedColor, $"result {name}: pressed colour is immediate {Color(surface)}");
            capture(window, "result", $"states/zh-Hans-result-{name}-pressed@2x.png");
            window.MouseMove(new Point(1, 1));
            window.MouseUp(new Point(1, 1), MouseButton.Left);
            button.IsEnabled = false;
            Dispatcher.UIThread.RunJobs();
            check(Color(surface) == "#FF1E2530" && button.Foreground is ISolidColorBrush { Color: var foreground }
                && foreground == Avalonia.Media.Color.FromRgb(100, 116, 139), $"result {name}: disabled colours");
            button.IsEnabled = true;
        }

        window.SetContent(sample, L10n.Get("DesktopInput.CopyToUse"));
        Run(window.CopyAsync());
        check(copied == sample && label.Text == L10n.Get("ResultWindow.Copied") && !copy.IsEnabled && Find<Viewbox>(window, "CopiedIcon").IsVisible,
            "result: copies the full untruncated text with feedback");
        capture(window, "result", "states/zh-Hans-result-copied@2x.png");
        Wait(450, () => window.Dismissed);
        check(window.Dismissed && !window.IsVisible, "result: copy dismisses after 400 ms");
        window.Show();
        window.SetContent("新结果", "下一次"); Run(window.CopyAsync()); window.SetContent(sample, "新结果替换旧结果");
        Wait(450, () => window.Dismissed);
        check(!window.Dismissed && copy.IsEnabled && label.Text == L10n.Get("MainWindow.Copy"), "result: new content cancels the old copy timer");

        window.SetContent("", L10n.Get("App.ResultTimeout"), true, true);
        CheckHeader("retry");
        check(retry.IsVisible && !copy.IsVisible, "result: retry without text has no copy button");
        int retried = 0; window.RetryRequested += () => retried++;
        Click(window, retry); window.RequestRetry();
        check(retried == 1 && !retry.IsEnabled && window.Dismissed, "result: retry raises once and dismisses");
        window.Show();
        window.SetContent(Partial, L10n.Get("App.ResultTimeout"), true, true);
        Dispatcher.UIThread.RunJobs();
        CheckHeader("partial-error");
        check(copy.IsVisible && copy.IsEnabled && retry.IsVisible && preview.IsVisible, "result: partial error allows copy and retry");
        var retrySurface = retry.GetVisualDescendants().OfType<Border>().First(b => b.Name == "Surface");
        var copySurface = copy.GetVisualDescendants().OfType<Border>().First(b => b.Name == "Surface");
        check(retry.Bounds.Height == 32 && copy.Bounds.Height == 32 && retrySurface.CornerRadius == copySurface.CornerRadius && copySurface.CornerRadius.TopLeft == 8
            && Color(retrySurface) == "#FF181E29" && retrySurface.BorderThickness == new Thickness(1) && Color(copySurface) == "#FF0F766E",
            "result: partial-error buttons share height and radius with outlined Retry and solid jade Copy");
        Run(window.CopyAsync());
        check(copied == Partial, "result: partial error copies the original text");
        window.SetContent("", L10n.Get("App.RecordingGone"), true);
        check(!retry.IsVisible && !copy.IsVisible && !copy.IsEnabled && reason.IsVisible, "result: unrecoverable error has no retry");
        Dispatcher.UIThread.RunJobs();
        Click(window, window.ToastClose);
        check(window.Dismissed, "result: close dismisses");
        window.Show();
        window.SetContent("", "失败", true, true);
        CheckHeader("short-error");
        check(card.Bounds.Width == 360, "result: short error keeps the card width");
        window.SetContent(new string('长', 10000), "长文本");
        var longSize = window.MeasureContent();
        check(Math.Abs(longSize.Width - size.Width) < .01 && longSize.Height > size.Height && window.ResultScroll.Viewport.Height <= 220,
            $"result: long text grows to a bounded scrolling viewport (actual {longSize}, baseline {size})");
        window.ResultScroll.ScrollToEnd(); Pump();
        check(window.Result.Text?.Length == 10000 && window.ResultScroll.Offset.Y > 0
            && Math.Abs(window.ResultScroll.Offset.Y + window.ResultScroll.Viewport.Height - window.ResultScroll.Extent.Height) < 1,
            "long result retains the full text and can scroll to its end");
        window.SetStreamingContent(Streaming);
        Dispatcher.UIThread.RunJobs();
        var scroll = Find<ScrollViewer>(window, "ResultScroll");
        check(scroll.Bounds.Height == 220 && scroll.Offset.Y > 0 && Math.Abs(scroll.Offset.Y + scroll.Viewport.Height - scroll.Extent.Height) < 1 && !Find<StackPanel>(window, "Actions").IsVisible,
            $"result: streaming text wraps to 220 DIP and scrolls to the end (offset {scroll.Offset.Y}, extent {scroll.Extent.Height})");
    }

    static void ClipboardFailureChecks(Action<bool, string> check)
    {
        bool busy = true;
        string written = "";
        var failing = new ResultWindow(NoPlatformWindows, text => busy ? Task.FromException(new InvalidOperationException()) : Task.FromResult(written = text)) { Offscreen = true };
        try
        {
            failing.Show();
            const string retained = "保留结果\r\n完整原文";
            failing.SetContent(retained, "复制失败");
            Run(failing.CopyAsync());
            var copy = Find<Button>(failing, "Copy");
            check(copy.IsEnabled && !failing.Dismissed && Find<TextBlock>(failing, "Reason").IsVisible
                && Find<TextBlock>(failing, "Reason").Text == L10n.Get("ResultWindow.ClipboardBusy"), "result: clipboard failure keeps the card and allows another try");
            busy = false;
            Run(failing.CopyAsync());
            check(written == retained && !copy.IsEnabled, "result: clipboard retry copies the retained original");
            Wait(450, () => failing.Dismissed);
            check(failing.Dismissed, "result: clipboard retry dismisses after success");
        }
        finally { failing.Close(); }
    }

    static string Color(Border surface)
    {
        var color = ((ISolidColorBrush)surface.Background!).Color;
        return $"#{color.A:X2}{color.R:X2}{color.G:X2}{color.B:X2}";
    }

    static void Click(Window window, Button button)
    {
        if (!button.IsEffectivelyVisible) return;
        var center = Center(button, window);
        window.MouseMove(center);
        window.MouseDown(center, MouseButton.Left);
        window.MouseUp(center, MouseButton.Left);
        window.MouseMove(new Point(1, 1));
        Dispatcher.UIThread.RunJobs();
    }

    static void Run(Task task)
    {
        Dispatcher.UIThread.RunJobs();
        task.GetAwaiter().GetResult();
        Dispatcher.UIThread.RunJobs();
    }

    // Dispatcher timers only fire inside the dispatcher loop (RunJobs runs queued jobs only), so
    // run the loop until the condition holds or the time is up.
    static void Wait(int milliseconds, Func<bool> done)
    {
        using var stop = new CancellationTokenSource(milliseconds);
        var poll = new DispatcherTimer(TimeSpan.FromMilliseconds(10), DispatcherPriority.Background, (_, _) => { if (done()) stop.Cancel(); });
        poll.Start();
        try { if (!done()) Dispatcher.UIThread.MainLoop(stop.Token); }
        finally { poll.Stop(); }
        Dispatcher.UIThread.RunJobs();
    }
}
