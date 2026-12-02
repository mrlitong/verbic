using System.IO;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.VisualTree;

namespace Verbic;

internal static partial class PreviewDiagnostics
{
    static PerformanceSnapshot PerformanceFixture(bool streaming = false, int count = 24, bool gaps = false, bool legacy = false, bool mixed = false)
    {
        var config = new AttemptConfiguration(streaming, true, false, Guid.Parse("7fa09fd0-f3e4-4b41-b873-5089c589b7bd"),
            streaming ? RecognitionStrategy.Continuous : RecognitionStrategy.Batch);
        if (legacy) config = config with { Model = "local-qwen3-asr-1.7b-bf16" };
        var session = Guid.Parse("0a0a0a0a-1111-4321-abcd-0123456789ab");

        if (mixed && !streaming && !legacy && count >= 24)
        {
            // 33 deterministic entries: 26 within the last 7 days (including 1 manual retry, 1 timeout failure
            // with missing post-stop stages & no HTTP status, 1 correction fallback + card, 1 input error + card,
            // 1 cancellation, and 22-23 completed samples so P95 stays populated) plus 7 older active days for 30-day trend truncation.
            var mixedEntries = Enumerable.Range(0, 33).Select(i =>
            {
                var id = Guid.Parse("12d7f041-4280-499a-c000-" + i.ToString("D12"));
                var at = i < 26 ? Now.AddHours(-i * 5) : Now.AddDays(-(i - 19));
                bool isRetry = i == 3;
                if (gaps && i == 6)
                {
                    return new PerformanceEntry(new(1, session, id, at, "0.1.0+sample.813a284", config, false, null));
                }
                if (i == 2)
                {
                    var partialStages = new Dictionary<AttemptStage, long>
                    {
                        [AttemptStage.Confirmed] = 40,
                        [AttemptStage.MicrophoneStarted] = 50,
                        [AttemptStage.StopRequested] = 20000,
                        [AttemptStage.Failed] = 28000,
                        [AttemptStage.Finished] = 28020
                    };
                    var timeoutSummary = new AttemptSummary(id, at, "0.1.0+sample.813a284", false, false, AttemptOutcome.Failure,
                        FailureKind.Timeout, false, false, 8, partialStages, 1,
                        [new RecognitionTiming("01234567-89ab-cdef-0123-456789abcdef") { RequestedMs = 20050, HttpStatus = null }])
                    {
                        Configuration = config, Model = config.Model, CapturedBytes = 20 * 32000, PressToFirstAudioMs = 55
                    };
                    return new PerformanceEntry(new(1, session, id, at, timeoutSummary.Build, config, false, timeoutSummary));
                }
                if (i == 5)
                {
                    var cancelStages = new Dictionary<AttemptStage, long>
                    {
                        [AttemptStage.Confirmed] = 40,
                        [AttemptStage.MicrophoneStarted] = 50,
                        [AttemptStage.CancelRequested] = 4200,
                        [AttemptStage.Finished] = 4240
                    };
                    var cancelSummary = new AttemptSummary(id, at, "0.1.0+sample.813a284", false, false, AttemptOutcome.Cancelled,
                        FailureKind.Cancelled, false, false, 0, cancelStages, 0, [])
                    {
                        Configuration = config, Model = config.Model, CapturedBytes = 4 * 32000, PressToFirstAudioMs = 52
                    };
                    return new PerformanceEntry(new(1, session, id, at, cancelSummary.Build, config, false, cancelSummary));
                }

                var stages = new Dictionary<AttemptStage, long>
                {
                    [AttemptStage.Confirmed] = 40, [AttemptStage.MicrophoneStarted] = 50,
                    [AttemptStage.StopRequested] = 20000, [AttemptStage.Recognized] = 21200 + (i % 12) * 35,
                    [AttemptStage.CorrectionStarted] = 21200 + (i % 12) * 35, [AttemptStage.CorrectionFinished] = 22000 + (i % 12) * 35,
                    [AttemptStage.DeliveryStarted] = 22010 + (i % 12) * 35, [AttemptStage.PasteDispatched] = 22100 + (i % 12) * 35,
                    [AttemptStage.DeliveryFinished] = 25100 + (i % 12) * 35
                };
                bool fallback = i == 1;
                bool inputErr = i == 4;
                bool card = fallback || inputErr;
                if (card) stages.Remove(AttemptStage.PasteDispatched);

                var summary = new AttemptSummary(id, at, "0.1.0+sample.813a284", false, isRetry, AttemptOutcome.Success,
                    FailureKind.None, false, card, 12, stages, 1,
                    [new RecognitionTiming("01234567-89ab-cdef-0123-456789abcdef") { RequestedMs = 20050, ResultMs = 21200 + (i % 12) * 35, HttpStatus = 200 }])
                {
                    Configuration = config,
                    Model = config.Model,
                    CapturedBytes = 20 * 32000,
                    RecognitionWaitMs = 1150 + (i % 12) * 35,
                    PressToFirstAudioMs = 55,
                    Correction = fallback ? CorrectionOutcome.Timeout : CorrectionOutcome.Success,
                    DeliveryReason = fallback ? nameof(InputReason.NoTarget) : inputErr ? nameof(InputReason.PasteRejected) : nameof(InputReason.PasteDispatched)
                };
                return new PerformanceEntry(new(1, session, id, at, summary.Build, config, isRetry, summary));
            }).ToArray();
            return new(mixedEntries, Rejected: gaps ? 1 : 0);
        }

        var entries = Enumerable.Range(0, count).Select(i =>
        {
            var id = Guid.Parse((streaming ? "12d7f041-4280-499a-b000-" : "12d7f041-4280-499a-a000-") + i.ToString("D12")); var at = Now.AddHours(-i * 5);
            var stages = new Dictionary<AttemptStage, long>
            {
                [AttemptStage.Confirmed] = 40, [AttemptStage.MicrophoneStarted] = 50, [AttemptStage.FirstResult] = 800,
                [AttemptStage.StopRequested] = 20000, [AttemptStage.Recognized] = 21200 + i * 30,
                [AttemptStage.CorrectionStarted] = 21200 + i * 30, [AttemptStage.CorrectionFinished] = 22000 + i * 30,
                [AttemptStage.DeliveryStarted] = 22010 + i * 30, [AttemptStage.DeliveryFinished] = 22100 + i * 30
            };
            if (!streaming)
            {
                stages.Remove(AttemptStage.FirstResult);
                stages[AttemptStage.PasteDispatched] = stages[AttemptStage.DeliveryFinished];
                stages[AttemptStage.DeliveryFinished] += 3000;
            }
            else
            {
                stages.Remove(AttemptStage.CorrectionStarted);
                stages.Remove(AttemptStage.CorrectionFinished);
                stages[AttemptStage.DeliveryStarted] = 21210 + i * 30;
                stages[AttemptStage.DeliveryFinished] = 21300 + i * 30;
            }
            var summary = new AttemptSummary(id, at, "0.1.0+sample.813a284", streaming, false, AttemptOutcome.Success,
                FailureKind.None, false, i == 2, 12, stages, 1,
                [new RecognitionTiming("01234567-89ab-cdef-0123-456789abcdef") { RequestedMs = 20050, ResultMs = 21200, HttpStatus = streaming ? null : 200 }])
            { Configuration = config, Model = config.Model, CapturedBytes = 20 * 32000, RecognitionWaitMs = 1150 + i * 30,
                PressToFirstAudioMs = 55, Correction = streaming ? null : CorrectionOutcome.Success,
                DeliveryReason = streaming ? nameof(InputReason.Streaming) : nameof(InputReason.PasteDispatched) };
            return new PerformanceEntry(new(1, session, id, at, summary.Build, config, false, gaps && i == 0 ? null : summary));
        }).ToArray();
        return new(entries, Rejected: gaps ? 1 : 0);
    }

    static IEnumerable<PreviewTarget> PerformanceTargets()
    {
        foreach (string state in new[]
        {
            "overview", "minimum", "few", "few-minimum", "trend", "records",
            "details", "details-partial", "instant", "instant-details",
            "empty", "gaps", "error", "clear", "busy", "legacy"
        })
        {
            bool isStreaming = state is "instant" or "instant-details";
            bool isFew = state is "few" or "few-minimum";
            bool isMin = state is "minimum" or "few-minimum";
            bool useMixed = !isStreaming && !isFew && state is not ("empty" or "legacy");
            var fixture = NewFixture(busy: state == "busy");
            var snapshot = PerformanceFixture(isStreaming, state == "empty" ? 0 : isFew ? 3 : 24, state == "gaps", state == "legacy", mixed: useMixed);
            fixture.State.ReadPerformance = _ => state == "error" ? Task.FromException<PerformanceSnapshot>(new IOException("fixture")) : Task.FromResult(snapshot);
            if (isStreaming) UseSettings(fixture, s => s with { StreamingOutput = true });
            yield return new("performance-" + state, () =>
            {
                var window = new MainWindow(fixture.State);
                if (isMin) { window.Width = window.MinWidth; window.Height = window.MinHeight; }
                window.ShowPerformance(); return window;
            }, (window, check) =>
            {
                var view = ((MainWindow)window).PerformancePage;
                check(((MainWindow)window).SelectedPage == MainPage.Performance, "performance: shared navigation selects diagnostics");
                check(Find<TextBlock>(view, "RefreshLabel").Text == L10n.Get("Performance.Refresh"), "performance: existing view follows language");
                check(Find<Button>(view, "ClearButton").IsEnabled == (state != "busy"), "performance: clear obeys activity state");
                if (state is "overview" or "minimum")
                {
                    check(Find<WrapPanel>(view, "OutcomeBadges").Children.Count == 6
                        && Find<TextBlock>(view, "ExcludedCounts").IsVisible
                        && Find<TextBlock>(view, "ExcludedCounts").Text == L10n.Format("Performance.ExcludedCancelled", 1)
                        && Find<TextBlock>(view, "RateNote").IsVisible
                        && Find<TextBlock>(view, "RateNote").TextWrapping == TextWrapping.Wrap
                        && !Find<TextBlock>(view, "TrendLimitNote").IsVisible,
                        $"performance ({state}): completion card renders all 6 health badges, cancelled count and wrapped overlap note");
                }
                if (state == "gaps")
                {
                    check(Find<TextBlock>(view, "ExcludedCounts").IsVisible
                        && Find<TextBlock>(view, "ExcludedCounts").Text!.Contains(L10n.Format("Performance.ExcludedIncomplete", 1)),
                        "performance (gaps): excluded counts surface incomplete records");
                }
                if (state == "trend")
                {
                    check(Find<TextBlock>(view, "TrendLimitNote").IsVisible
                        && Find<TextBlock>(view, "TrendLimitNote").Text == L10n.Get("Performance.RecentActiveDays")
                        && Find<StackPanel>(view, "TrendRows").Children.Count == 10,
                        "performance (trend): 30-day trend displays the last 10 active days note when truncated");
                }
                if (state == "details-partial")
                {
                    string expectedMissingHttp = L10n.Format("Performance.HttpStatus", L10n.Get("Performance.Missing"));
                    check(Find<TextBlock>(view, "DetailHttpStatus").Text == expectedMissingHttp
                        && Find<Grid>(view, "DetailStageBar").Children.Count == 1,
                        "performance (details-partial): missing HTTP status renders dash instead of strategy name and partial bar renders only recorded stages");
                }
                if (state == "instant-details")
                {
                    string expectedMissingHttp = L10n.Format("Performance.HttpStatus", L10n.Get("Performance.Missing"));
                    var stageGrid = Find<Grid>(view, "DetailStageGrid");
                    var firstCell = stageGrid.Children.OfType<Control>().First(c => Grid.GetColumn(c) == 0);
                    check(Find<TextBlock>(view, "DetailHttpStatus").Text == expectedMissingHttp
                        && Find<Grid>(view, "DetailStageBar").Children.Count == 2
                        && firstCell is Border && !firstCell.GetVisualDescendants().OfType<Ellipse>().Any(),
                        "performance (instant-details): streaming stage bar includes only post-stop stages while First word renders as a standalone leading metric");
                }
                if (state == "legacy") check(Find<TextBlock>(view, "DetailModel").Text!.Contains("local-qwen3-asr-1.7b-bf16")
                    && Find<TextBlock>(view, "DetailText").Text!.Contains("local-qwen3-asr-1.7b-bf16")
                    && Find<ComboBox>(view, "Group").Items.Cast<string>().Any(x => x.Contains("local-qwen3-asr-1.7b-bf16")),
                    "performance: legacy model remains visible in groups and record details");
                if (isFew) check(Find<TextBlock>(view, "P95Value").Text == L10n.Get("Performance.Missing")
                    && Find<TextBlock>(view, "WaitSamples").Text == L10n.Format("Performance.BelowP95Threshold", 3)
                    && Find<TextBlock>(view, "WaitSamples").TextWrapping == TextWrapping.Wrap,
                    $"performance ({state}): P95 is absent below sample threshold with wrapped explanation");
                if (state == "error") check(Find<TextBlock>(view, "Status").Text == L10n.Get("Performance.ReadFailed") && !Find<TextBlock>(view, "Empty").IsVisible,
                    "performance: read failure is not a normal empty state");
                if (isStreaming) check(view.SelectedMode == DiagnosticModeFilter.Streaming
                    && Find<RadioButton>(view, "ModeStreaming").IsChecked == true,
                    "performance: streaming mode selection survives language changes");
            }, window =>
            {
                var view = ((MainWindow)window).PerformancePage;
                if (state == "error") { _ = view.RefreshAsync(); Pump(); }
                else view.ShowSnapshot(snapshot);
                if (state == "trend")
                {
                    view.SelectPeriod(DiagnosticPeriodFilter.Days30);
                    Pump();
                    Find<ScrollViewer>(view, "PerformanceScroll").Offset = new Vector(0, Find<StackPanel>(view, "TrendSection").Bounds.Y);
                }
                else if (state is "details" or "legacy" or "instant-details")
                {
                    view.SelectRecord(snapshot.Entries[0].Id);
                    Pump();
                    Find<ScrollViewer>(view, "PerformanceScroll").Offset = new Vector(0, Find<StackPanel>(view, "RecentSection").Bounds.Y);
                }
                else if (state == "details-partial")
                {
                    view.SelectRecord(snapshot.Entries[2].Id);
                    Pump();
                    Find<ScrollViewer>(view, "PerformanceScroll").Offset = new Vector(0, Find<StackPanel>(view, "RecentSection").Bounds.Y);
                }
                else if (state == "records")
                {
                    Pump();
                    Find<ScrollViewer>(view, "PerformanceScroll").Offset = new Vector(0, Find<StackPanel>(view, "RecentSection").Bounds.Y);
                }
                else if (state == "clear")
                {
                    Find<Button>(view, "ClearButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Pump();
                    Find<ScrollViewer>(view, "PerformanceScroll").ScrollToEnd();
                }
                else Find<ScrollViewer>(view, "PerformanceScroll").ScrollToHome();
            });
        }
    }

    static void PerformanceBehaviourChecks(Action<bool, string> check)
    {
        var fixture = NewFixture(); int reads = 0, clears = 0;
        var batchSnap = PerformanceFixture(streaming: false, count: 20);
        var streamSnap = PerformanceFixture(streaming: true, count: 6);
        var combined = new PerformanceSnapshot(batchSnap.Entries.Concat(streamSnap.Entries).OrderByDescending(e => e.Record.At).ToArray());
        fixture.State.ReadPerformance = clear =>
        {
            reads++;
            if (clear) { clears++; return Task.FromResult(new PerformanceSnapshot([])); }
            return Task.FromResult(combined);
        };
        var window = new MainWindow(fixture.State); window.Show(); Pump();
        try
        {
            var view = window.PerformancePage;
            check(reads == 0, "hidden performance page performs no background query");
            window.ShowPerformance(); Pump();
            check(reads == 1, "entering performance page loads its snapshot");
            window.ShowSettings(); int hiddenReads = reads; UseSettings(fixture, s => s with { Polish = !s.Polish }); Pump();
            check(reads == hiddenReads, "hidden performance page does not refresh on settings activity");
            window.ShowPerformance(); Pump();

            // Segmented period & mode filter switching and preservation across live language changes.
            check(view.SelectedMode == DiagnosticModeFilter.Batch && view.SelectedPeriod == DiagnosticPeriodFilter.Days7,
                "diagnostics default to Batch mode and 7-day period when streaming is off");
            Press(Find<RadioButton>(view, "ModeAll")); Pump();
            Press(Find<RadioButton>(view, "Period30")); Pump();
            Find<ComboBox>(view, "Duration").SelectedIndex = 3; Pump(); // Long >= 30s -> 0 matches in 20s fixture, switch back to Medium (20s)
            Find<ComboBox>(view, "Duration").SelectedIndex = 2; Pump();
            check(view.SelectedMode == DiagnosticModeFilter.All && view.SelectedPeriod == DiagnosticPeriodFilter.Days30
                && Find<TextBlock>(view, "CompletionRateValue").Text == "100%",
                "switching to All modes + 30 days + Medium duration aggregates matching batch and streaming attempts");

            foreach (var lang in L10n.Languages)
            {
                L10n.SetLanguage(lang.Culture); Pump();
                check(view.SelectedMode == DiagnosticModeFilter.All && Find<RadioButton>(view, "ModeAll").IsChecked == true
                    && view.SelectedPeriod == DiagnosticPeriodFilter.Days30 && Find<RadioButton>(view, "Period30").IsChecked == true
                    && Find<ComboBox>(view, "Duration").SelectedIndex == 2,
                    $"diagnostics period, mode and duration selections survive switching to {lang.Culture}");
            }
            L10n.SetLanguage("zh-Hans"); Pump();

            // Copy single-attempt diagnostic details & timeline disclosure toggle.
            Press(Find<Button>(view, "CopyDetailButton")); Pump();
            check(fixture.Copied.Count >= 1 && fixture.Copied[^1].Contains(view.SelectedRecordId!.Value.ToString())
                && window.Toast.IsVisible && window.Feedback.Text == L10n.Get("Performance.DetailCopied"),
                "clicking Copy details copies the full structured diagnostic text and shows toast");

            var rawPanel = Find<Border>(view, "RawDetailPanel");
            check(!rawPanel.IsVisible, "raw timeline text stays collapsed by default");
            Press(Find<Button>(view, "ToggleRawDetailButton")); Pump();
            check(rawPanel.IsVisible, "toggling timeline reveals full diagnostic stage text");
            Press(Find<Button>(view, "ToggleRawDetailButton")); Pump();
            check(!rawPanel.IsVisible, "toggling timeline again collapses raw text");

            // Active (in-progress) attempts surface in ExcludedCounts alongside completed metrics.
            Find<ComboBox>(view, "Duration").SelectedIndex = 0; Pump();
            var activeRecord = new PerformanceRecord(1, Guid.NewGuid(), Guid.NewGuid(), Now.AddMinutes(-1), "0.1.0+sample",
                batchSnap.Entries[0].Record.Configuration, false, null);
            view.ShowSnapshot(new PerformanceSnapshot(batchSnap.Entries.Prepend(new PerformanceEntry(activeRecord, Active: true)).ToArray()));
            Pump();
            check(Find<TextBlock>(view, "ExcludedCounts").IsVisible
                && Find<TextBlock>(view, "ExcludedCounts").Text == L10n.Format("Performance.ExcludedActive", 1),
                "active in-progress entry surfaces in ExcludedCounts on the completion rate card");
            view.ShowSnapshot(combined); Pump();

            // Minimum-width (988x685) slack guard across all languages.
            window.Width = window.MinWidth; window.Height = window.MinHeight; Pump();
            double minHeaderSlack = Windows ? 16 : 36;
            foreach (var lang in L10n.Languages)
            {
                L10n.SetLanguage(lang.Culture); Pump();
                var issues = LayoutIssues(window, $"perf-min/{lang.Culture}").ToList();
                double headingRight = Find<TextBlock>(view, "Heading").TranslatePoint(new Point(Find<TextBlock>(view, "Heading").Bounds.Width, 0), window)!.Value.X;
                double refreshLeft = Find<Button>(view, "RefreshButton").TranslatePoint(default, window)!.Value.X;
                check(issues.Count == 0 && refreshLeft - headingRight >= minHeaderSlack,
                    $"988x685 diagnostics header retains >= {minHeaderSlack:0} DIP slack in {lang.Culture} (actual {refreshLeft - headingRight:0.#} DIP): " + string.Join("; ", issues));
            }
            L10n.SetLanguage("zh-Hans"); Pump();

            fixture.State.BeginDataTransfer(); view.ClearAsync().GetAwaiter().GetResult();
            check(clears == 0, "performance clear cannot race a data transfer");
            fixture.State.EndDataTransfer();
            var clearing = view.ClearAsync(); Pump();
            check(clearing.IsCompletedSuccessfully && clears == 1 && fixture.State.CanChangeData && view.Empty.IsVisible,
                "performance clear releases its data-transfer activity after completion and shows empty state");
        }
        finally { fixture.State.Exiting = true; window.Close(); }
    }
}
