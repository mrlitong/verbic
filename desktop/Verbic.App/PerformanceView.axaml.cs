using System.ComponentModel;
using System.Globalization;
using System.IO;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;

namespace Verbic;

internal enum DiagnosticPeriodFilter { Days7, Days30, All }
internal enum DiagnosticModeFilter { All, Batch, Streaming }

public partial class PerformanceView : UserControl, IDisposable
{
    AppState app = null!;
    PerformanceSnapshot snapshot = new([]);
    PerformanceEntry[] entries = [], recent = [];
    AttemptConfiguration[] groups = [];
    DiagnosticPeriodFilter periodFilter = DiagnosticPeriodFilter.Days7;
    DiagnosticModeFilter modeFilter = DiagnosticModeFilter.Batch;
    Guid? selected;
    int page, generation;
    bool active, loading, updating, initialized, clearing, rawDetailExpanded;
    string? statusKey;

    internal DiagnosticPeriodFilter SelectedPeriod => periodFilter;
    internal DiagnosticModeFilter SelectedMode => modeFilter;
    internal Guid? SelectedRecordId => selected;
    internal Func<Task<(DiagnosticExportResult? Result, bool Failed)>>? Export { get; set; }
    public event Action<Func<string>, bool>? FeedbackRequested;

    public PerformanceView() => InitializeComponent();

    internal void Initialize(AppState state)
    {
        app = state;
        initialized = true;
        app.ActivityChanged += ActivityChanged;
        L10n.Instance.PropertyChanged += LanguageChanged;
        SelectModeInternal(app.Config.StreamingOutput ? DiagnosticModeFilter.Streaming : DiagnosticModeFilter.Batch, render: false);
        Labels();
    }

    internal void Enter()
    {
        if (active) return;
        active = true;
        _ = RefreshAsync();
    }

    internal void Leave()
    {
        active = false;
        generation++;
        loading = false;
        ClearConfirmation.IsVisible = false;
    }

    public void Dispose()
    {
        Leave();
        app.ActivityChanged -= ActivityChanged;
        L10n.Instance.PropertyChanged -= LanguageChanged;
    }

    void ActivityChanged()
    {
        UpdateButtons();
        if (active && app.CanChangeData && !clearing) _ = RefreshAsync();
    }

    void LanguageChanged(object? sender, PropertyChangedEventArgs e)
    {
        Labels();
        Render();
    }

    void Labels()
    {
        if (!initialized) return;
        updating = true;
        SetOptions(Duration, [
            L10n.Get("Performance.AudioAll"),
            L10n.Get("Performance.AudioShort"),
            L10n.Get("Performance.AudioMedium"),
            L10n.Get("Performance.AudioLong"),
            L10n.Get("Performance.AudioUnknown")
        ]);
        UpdateRawDetailToggleText();
        updating = false;
    }

    static void SetOptions(ComboBox box, string[] labels)
    {
        int current = Math.Max(0, box.SelectedIndex);
        box.ItemsSource = labels;
        box.SelectedIndex = Math.Min(current, labels.Length - 1);
    }

    internal void SelectPeriod(DiagnosticPeriodFilter value) => SelectPeriodInternal(value, render: true);
    internal void SelectMode(DiagnosticModeFilter value) => SelectModeInternal(value, render: true);

    void SelectPeriodInternal(DiagnosticPeriodFilter value, bool render)
    {
        periodFilter = value;
        updating = true;
        Period7.IsChecked = value == DiagnosticPeriodFilter.Days7;
        Period30.IsChecked = value == DiagnosticPeriodFilter.Days30;
        PeriodAll.IsChecked = value == DiagnosticPeriodFilter.All;
        updating = false;
        if (render && initialized) { page = 0; selected = null; Render(); }
    }

    void SelectModeInternal(DiagnosticModeFilter value, bool render)
    {
        modeFilter = value;
        updating = true;
        ModeAll.IsChecked = value == DiagnosticModeFilter.All;
        ModeBatch.IsChecked = value == DiagnosticModeFilter.Batch;
        ModeStreaming.IsChecked = value == DiagnosticModeFilter.Streaming;
        updating = false;
        if (render && initialized) { page = 0; selected = null; Render(); }
    }

    void Period_Click(object? sender, RoutedEventArgs e)
    {
        if (!initialized || updating) return;
        var next = sender == Period30 ? DiagnosticPeriodFilter.Days30
            : sender == PeriodAll ? DiagnosticPeriodFilter.All
            : DiagnosticPeriodFilter.Days7;
        if (next == periodFilter) return;
        SelectPeriodInternal(next, render: true);
    }

    void Mode_Click(object? sender, RoutedEventArgs e)
    {
        if (!initialized || updating) return;
        var next = sender == ModeAll ? DiagnosticModeFilter.All
            : sender == ModeStreaming ? DiagnosticModeFilter.Streaming
            : DiagnosticModeFilter.Batch;
        if (next == modeFilter) return;
        SelectModeInternal(next, render: true);
    }

    internal async Task RefreshAsync()
    {
        if (!active || loading || clearing) return;
        int version = ++generation;
        loading = true;
        statusKey = "Performance.Loading";
        ShowStatus();
        UpdateButtons();
        try
        {
            var next = await app.ReadPerformance(false);
            if (!active || version != generation) return;
            snapshot = next;
            statusKey = next.Unreadable > 0 && next.Entries.Count == 0 ? "Performance.ReadFailed" : null;
            Render();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or TimeoutException)
        {
            if (!active || version != generation) return;
            // Never present old values as a successful refresh after an unreadable snapshot.
            snapshot = new([]);
            statusKey = "Performance.ReadFailed";
            Render();
            EmptyCard.IsVisible = Empty.IsVisible = false;
        }
        finally
        {
            if (version == generation)
            {
                loading = false;
                ShowStatus();
                UpdateButtons();
            }
        }
    }

    void ShowStatus()
    {
        bool hasStatus = statusKey is not null;
        StatusBanner.IsVisible = hasStatus;
        Status.IsVisible = hasStatus;
        Status.Text = statusKey is null ? "" : L10n.Get(statusKey);
        bool isError = statusKey is "Performance.ReadFailed" or "Performance.ClearFailed" or "Diagnostics.Failed";
        BindBrush(Status, TextBlock.ForegroundProperty, isError ? "DangerText" : "Secondary");
        BindBrush(StatusBanner, Border.BackgroundProperty, isError ? "DangerSoft" : "CardSubtle");
        BindBrush(StatusBanner, Border.BorderBrushProperty, isError ? "DangerBorder" : "Line");
    }

    void UpdateButtons()
    {
        if (!initialized) return;
        RefreshButton.IsEnabled = !loading && !clearing;
        ExportButton.IsEnabled = ClearButton.IsEnabled = ConfirmClearButton.IsEnabled
            = !clearing && app.CanChangeData && app.SettingsActivity == SettingsActivity.None;
    }

    void Filter_Changed(object? sender, SelectionChangedEventArgs e)
    {
        if (!initialized || updating) return;
        page = 0;
        selected = null;
        Render();
    }

    void Group_Changed(object? sender, SelectionChangedEventArgs e)
    {
        if (!updating) RenderTrend();
    }

    internal void ShowSnapshot(PerformanceSnapshot value)
    {
        snapshot = value;
        statusKey = null;
        Render();
    }

    PerformanceEntry[] FilterSnapshot(bool includeRetries)
    {
        var now = app.Now();
        var duration = (AudioDurationGroup)Math.Max(0, Duration.SelectedIndex);
        int? days = periodFilter switch
        {
            DiagnosticPeriodFilter.Days7 => 7,
            DiagnosticPeriodFilter.Days30 => 30,
            _ => null
        };
        if (days is { } d && modeFilter != DiagnosticModeFilter.All)
        {
            return PerformanceStatistics.Filter(snapshot, now, d, modeFilter == DiagnosticModeFilter.Streaming, duration, includeRetries);
        }
        return snapshot.Entries.Where(e =>
            (days is null || e.Record.At.LocalDateTime.Date >= now.LocalDateTime.Date.AddDays(1 - days.Value))
            && e.Record.At <= now
            && (modeFilter == DiagnosticModeFilter.All || e.Record.Configuration.Streaming == (modeFilter == DiagnosticModeFilter.Streaming))
            && (includeRetries || !e.Record.Retry)
            && (duration == AudioDurationGroup.All || e.DurationGroup == duration))
            .OrderByDescending(e => e.Record.At).ToArray();
    }

    void Render()
    {
        if (!initialized) return;
        entries = FilterSnapshot(includeRetries: false);
        recent = FilterSnapshot(includeRetries: true);

        Coverage.Text = snapshot.Oldest is { } first && snapshot.Newest is { } last
            ? L10n.Format("Performance.Coverage", first.LocalDateTime.ToString("M/d HH:mm", L10n.Culture), last.LocalDateTime.ToString("M/d HH:mm", L10n.Culture), snapshot.Entries.Count)
            : L10n.Get("Performance.NoCoverage");
        Coverage.IsVisible = statusKey != "Performance.ReadFailed";

        bool isEmpty = recent.Length == 0 && statusKey != "Performance.ReadFailed";
        EmptyCard.IsVisible = Empty.IsVisible = isEmpty;
        RecentSection.IsVisible = recent.Length > 0;
        GapPanel.IsVisible = snapshot.HasGaps || snapshot.Entries.Any(e => e.Outcome == PerformanceOutcome.Incomplete);
        Overview.IsVisible = TrendSection.IsVisible = entries.Length > 0;

        if (recent.Length == 0) selected = null;
        else if (selected is null || !recent.Any(r => r.Id == selected)) selected = recent[0].Id;

        RenderOverviewMetrics();

        var previous = Group.SelectedIndex >= 0 && Group.SelectedIndex < groups.Length ? groups[Group.SelectedIndex] : null;
        groups = entries.Select(e => e.Record.Configuration)
            .Where(c => c.CredentialRevision is not null && c.Strategy != RecognitionStrategy.Unknown)
            .Distinct().ToArray();
        updating = true;
        Group.ItemsSource = groups.Select((c, i) => L10n.Format("Performance.GroupLabel", i + 1, c.Model)).ToArray();
        Group.SelectedIndex = groups.Length == 0 ? -1 : Math.Max(0, Array.IndexOf(groups, previous));
        updating = false;

        RenderTrend();
        RenderRecent();
        RenderDetails();
        ShowStatus();
        UpdateButtons();
    }

    void RenderOverviewMetrics()
    {
        var metrics = PerformanceStatistics.Metrics(entries);
        MedianValue.Text = Seconds(metrics.Median);
        P95Value.Text = Seconds(metrics.P95);

        bool allStreaming = modeFilter == DiagnosticModeFilter.Streaming
            || (entries.Length > 0 && entries.All(e => e.Record.Configuration.Streaming));
        double? firstResultMedian = allStreaming
            ? PerformanceStatistics.Percentile(entries.Where(e => e.Outcome == PerformanceOutcome.Completed).Select(e => e.FirstResultWait), .5)
            : null;

        if (firstResultMedian is { } firstMs)
        {
            BindBrush(MedianBadge, Border.BackgroundProperty, "Selected");
            BindBrush(MedianBadgeDot, Shape.FillProperty, "Accent");
            BindBrush(MedianBadgeText, TextBlock.ForegroundProperty, "AccentText");
            MedianBadgeText.Text = L10n.Format("Performance.FirstResultBadge", Seconds(firstMs));
        }
        else if (metrics.WaitSamples > 0)
        {
            BindBrush(MedianBadge, Border.BackgroundProperty, "SuccessSoft");
            BindBrush(MedianBadgeDot, Shape.FillProperty, "Success");
            BindBrush(MedianBadgeText, TextBlock.ForegroundProperty, "SuccessText");
            MedianBadgeText.Text = L10n.Get("Performance.PostStopBadge");
        }
        else
        {
            BindBrush(MedianBadge, Border.BackgroundProperty, "CardSubtle");
            BindBrush(MedianBadgeDot, Shape.FillProperty, "Muted");
            BindBrush(MedianBadgeText, TextBlock.ForegroundProperty, "Secondary");
            MedianBadgeText.Text = L10n.Get("Performance.NoWaitSamplesBadge");
        }

        WaitSamples.Text = metrics.WaitSamples >= 20
            ? L10n.Format("Performance.BasedOnSamples", metrics.WaitSamples)
            : L10n.Format("Performance.BelowP95Threshold", metrics.WaitSamples);

        if (metrics.CompletionRate is { } rate)
        {
            CompletionRateValue.Text = rate.ToString("0.#", L10n.Culture) + "%";
            BindBrush(CompletionRateValue, TextBlock.ForegroundProperty, "SuccessText");
        }
        else
        {
            CompletionRateValue.Text = L10n.Get("Performance.Missing");
            BindBrush(CompletionRateValue, TextBlock.ForegroundProperty, "Ink");
        }

        OutcomeBadges.Children.Clear();
        OutcomeBadges.Children.Add(MicroBadge(L10n.Format("Performance.BadgeCompleted", metrics.Completed), "SuccessSoft", "SuccessText"));
        OutcomeBadges.Children.Add(MicroBadge(L10n.Format("Performance.BadgeTimeout", metrics.Timeouts),
            metrics.Timeouts > 0 ? "WarningSoft" : "CardSubtle",
            metrics.Timeouts > 0 ? "WarningText" : "Secondary"));
        OutcomeBadges.Children.Add(MicroBadge(L10n.Format("Performance.BadgeFailed", metrics.Failed),
            metrics.Failed > 0 ? "DangerSoft" : "CardSubtle",
            metrics.Failed > 0 ? "DangerText" : "Secondary"));
        if (metrics.CorrectionFallbacks > 0)
        {
            OutcomeBadges.Children.Add(MicroBadge(L10n.Format("Performance.BadgeFallback", metrics.CorrectionFallbacks), "WarningSoft", "WarningText"));
        }
        if (metrics.InputErrors > 0)
        {
            OutcomeBadges.Children.Add(MicroBadge(L10n.Format("Performance.BadgeInputError", metrics.InputErrors), "WarningSoft", "WarningText"));
        }
        if (metrics.Cards > 0)
        {
            OutcomeBadges.Children.Add(MicroBadge(L10n.Format("Performance.BadgeCard", metrics.Cards), "WarningSoft", "WarningText"));
        }

        var excluded = new List<string>(3);
        if (metrics.Cancelled > 0) excluded.Add(L10n.Format("Performance.ExcludedCancelled", metrics.Cancelled));
        if (metrics.Active > 0) excluded.Add(L10n.Format("Performance.ExcludedActive", metrics.Active));
        if (metrics.Incomplete > 0) excluded.Add(L10n.Format("Performance.ExcludedIncomplete", metrics.Incomplete));
        ExcludedCounts.Text = string.Join(" · ", excluded);
        ExcludedCounts.IsVisible = excluded.Count > 0;
    }

    Border MicroBadge(string text, string backgroundToken, string foregroundToken, Thickness? margin = null)
    {
        var label = new TextBlock
        {
            Text = text,
            FontSize = 11,
            FontWeight = FontWeight.SemiBold,
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center
        };
        BindBrush(label, TextBlock.ForegroundProperty, foregroundToken);
        var badge = new Border
        {
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(6, 1),
            Margin = margin ?? new Thickness(0, 0, 4, 3),
            Child = label
        };
        BindBrush(badge, Border.BackgroundProperty, backgroundToken);
        return badge;
    }

    void RenderTrend()
    {
        TrendRows.Children.Clear();
        TrendLimitNote.IsVisible = false;
        if (Group.SelectedIndex < 0 || Group.SelectedIndex >= groups.Length)
        {
            GroupHeader.IsVisible = false;
            TrendRows.Children.Add(SecondaryText(L10n.Get("Performance.UnknownGroup")));
            return;
        }

        var config = groups[Group.SelectedIndex];
        GroupHeader.IsVisible = groups.Length > 1 || config.Model is not (DashScopeSession.Model or BatchRecognition.Model);
        Group.IsVisible = groups.Length > 1;
        GroupInfo.Text = ConfigurationSummaryLine(config);

        var matches = entries.Where(e => e.Record.Configuration == config).ToArray();
        var dates = matches.Select(e => e.Record.At.LocalDateTime.Date).Distinct().OrderDescending().Take(10).ToArray();
        if (dates.Length == 0)
        {
            TrendRows.Children.Add(SecondaryText(L10n.Get("Performance.Empty")));
            return;
        }
        TrendLimitNote.IsVisible = periodFilter != DiagnosticPeriodFilter.Days7;

        var dayStats = dates.Select(date =>
        {
            var day = matches.Where(e => e.Record.At.LocalDateTime.Date == date).ToArray();
            var completed = day.Where(e => e.Outcome == PerformanceOutcome.Completed).ToArray();
            double? finish = PerformanceStatistics.Percentile(completed.Select(e => e.FinishWait), .5);
            double? recognition = PerformanceStatistics.Percentile(completed.Select(e => e.RecognitionWait), .5);
            double? correction = PerformanceStatistics.Percentile(completed.Select(e => e.CorrectionWait), .5);
            double? delivery = PerformanceStatistics.Percentile(completed.Select(e => e.DeliveryWait), .5);
            return (Date: date, Day: day, Finish: finish, Recognition: recognition, Correction: correction, Delivery: delivery);
        }).ToArray();

        double maxFinish = Math.Max(100, dayStats.Select(d => d.Finish ?? 0).DefaultIfEmpty(0).Max());
        string dateFormat = L10n.Get("Performance.TrendDateFormat");

        foreach (var item in dayStats)
        {
            var row = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("78,62,*,72"),
                VerticalAlignment = VerticalAlignment.Center
            };

            var dateText = new TextBlock
            {
                Text = item.Date.ToString(dateFormat, L10n.Culture),
                FontSize = 12.5,
                FontWeight = FontWeight.SemiBold,
                VerticalAlignment = VerticalAlignment.Center
            };
            row.Children.Add(dateText);

            var countText = new TextBlock
            {
                Text = L10n.Format(item.Day.Length == 1 ? "Performance.RunCountOne" : "Performance.RunCount", item.Day.Length),
                FontSize = 12,
                VerticalAlignment = VerticalAlignment.Center
            };
            BindBrush(countText, TextBlock.ForegroundProperty, "Muted");
            Grid.SetColumn(countText, 1);
            row.Children.Add(countText);

            var barTrack = new Border
            {
                Height = 10,
                CornerRadius = new CornerRadius(5),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(4, 0, 12, 0),
                ClipToBounds = true
            };
            BindBrush(barTrack, Border.BackgroundProperty, "CardSubtle");

            if (item.Finish is { } finishMs && finishMs > 0)
            {
                double fillRatio = Math.Clamp(finishMs / maxFinish, 0.14, 1.0);
                var ratioGrid = new Grid();
                ratioGrid.ColumnDefinitions.Add(new ColumnDefinition(fillRatio, GridUnitType.Star));
                if (fillRatio < 0.999) ratioGrid.ColumnDefinitions.Add(new ColumnDefinition(1.0 - fillRatio, GridUnitType.Star));

                double rec = Math.Max(0, item.Recognition ?? 0);
                double cor = Math.Max(0, item.Correction ?? 0);
                double del = Math.Max(0, item.Delivery ?? Math.Max(0, finishMs - rec - cor));
                if (rec + cor + del <= 0) rec = finishMs;

                var stackGrid = new Grid();
                int col = 0;
                void AddSegment(double weight, string brushKey)
                {
                    if (weight <= 0) return;
                    stackGrid.ColumnDefinitions.Add(new ColumnDefinition(weight, GridUnitType.Star));
                    var seg = new Border();
                    BindBrush(seg, Border.BackgroundProperty, brushKey);
                    Grid.SetColumn(seg, col++);
                    stackGrid.Children.Add(seg);
                }
                AddSegment(rec, "Accent");
                AddSegment(cor, "StagePolish");
                AddSegment(del, "StageDelivery");

                var barFill = new Border { CornerRadius = new CornerRadius(5), ClipToBounds = true, Child = stackGrid };
                ratioGrid.Children.Add(barFill);
                barTrack.Child = ratioGrid;
            }

            string builds = string.Join(", ", item.Day.Select(e => ShortBuild(e.Record.Build)).Distinct());
            ToolTip.SetTip(row, L10n.Format("Performance.TrendTooltip",
                Seconds(item.Recognition), Seconds(item.Correction), Seconds(item.Delivery), builds));

            Grid.SetColumn(barTrack, 2);
            row.Children.Add(barTrack);

            var totalText = new TextBlock
            {
                Text = Seconds(item.Finish),
                FontSize = 12.5,
                FontWeight = FontWeight.SemiBold,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(totalText, 3);
            row.Children.Add(totalText);

            TrendRows.Children.Add(row);
        }
    }

    void RenderRecent()
    {
        RecentRows.Children.Clear();
        const int pageSize = 4;
        int pages = Math.Max(1, (recent.Length + pageSize - 1) / pageSize);
        page = Math.Min(page, pages - 1);

        var slice = recent.Skip(page * pageSize).Take(pageSize).ToArray();
        var rowTheme = this.FindResource("RecordRowButton") as ControlTheme;

        for (int index = 0; index < slice.Length; index++)
        {
            var entry = slice[index];
            if (index > 0)
            {
                var divider = new Border { Height = 1 };
                BindBrush(divider, Border.BackgroundProperty, "Line");
                RecentRows.Children.Add(divider);
            }

            var grid = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("114,110,*,52,72"),
                VerticalAlignment = VerticalAlignment.Center
            };

            var timeText = new TextBlock
            {
                Text = FormatRowTime(entry.Record.At),
                FontSize = 12,
                VerticalAlignment = VerticalAlignment.Center
            };
            BindBrush(timeText, TextBlock.ForegroundProperty, "Secondary");
            ToolTip.SetTip(timeText, entry.Record.At.LocalDateTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
            grid.Children.Add(timeText);

            var modeLabel = new TextBlock
            {
                Text = ModeBadgeLabel(entry.Record.Configuration),
                FontSize = 11.5,
                VerticalAlignment = VerticalAlignment.Center
            };
            BindBrush(modeLabel, TextBlock.ForegroundProperty, "Secondary");
            var modePill = new Border
            {
                CornerRadius = new CornerRadius(999),
                Padding = new Thickness(8, 2),
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Center,
                Child = modeLabel
            };
            BindBrush(modePill, Border.BackgroundProperty, "CardSubtle");
            Grid.SetColumn(modePill, 1);
            grid.Children.Add(modePill);

            var statusGroup = new WrapPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            var outcomePill = CreateOutcomePill(entry);
            if (entry.Record.Retry)
            {
                outcomePill.Margin = new Thickness(0, 1, 5, 1);
                statusGroup.Children.Add(outcomePill);
                statusGroup.Children.Add(MicroBadge(L10n.Get("Performance.RetryShort"), "CardSubtle", "Secondary", new Thickness(0, 1, 0, 1)));
            }
            else
            {
                statusGroup.Children.Add(outcomePill);
            }
            Grid.SetColumn(statusGroup, 2);
            grid.Children.Add(statusGroup);

            var audioText = new TextBlock
            {
                Text = ShortAudioSeconds(entry.AudioSeconds),
                FontSize = 12,
                VerticalAlignment = VerticalAlignment.Center
            };
            BindBrush(audioText, TextBlock.ForegroundProperty, "Secondary");
            Grid.SetColumn(audioText, 3);
            grid.Children.Add(audioText);

            double? rowWait = entry.FinishWait ?? entry.Stage(AttemptStage.StopRequested, entry.DeliveryEnd) ?? entry.Stage(AttemptStage.StopRequested, AttemptStage.Finished);
            var waitText = new TextBlock
            {
                Text = Seconds(rowWait),
                FontSize = 12.5,
                FontWeight = FontWeight.SemiBold,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(waitText, 4);
            grid.Children.Add(waitText);

            var button = new Button { Theme = rowTheme, Content = grid, Tag = entry.Id };
            button.Classes.Set("selected", entry.Id == selected);
            button.Click += (_, _) =>
            {
                selected = entry.Id;
                RenderRecent();
                RenderDetails();
                Dispatcher.UIThread.Post(() => Details.BringIntoView(), DispatcherPriority.Loaded);
            };
            RecentRows.Children.Add(button);
        }

        PaginationBar.IsVisible = pages > 1;
        PageLabel.Text = L10n.Format("Performance.Page", page + 1, pages);
        PreviousButton.IsEnabled = page > 0;
        NextButton.IsEnabled = page + 1 < pages;
    }

    Border CreateOutcomePill(PerformanceEntry entry)
    {
        string? iconKey = null;
        string bg = "CardSubtle", fg = "Secondary", text;
        if (entry.Outcome == PerformanceOutcome.Completed)
        {
            iconKey = "IconCheck";
            if (entry.CorrectionFallback)
            {
                text = L10n.Get("Performance.StatusFallback");
                bg = "WarningSoft";
                fg = "WarningText";
            }
            else
            {
                text = L10n.Get("Performance.OutcomeCompleted");
                bg = "SuccessSoft";
                fg = "SuccessText";
            }
        }
        else if (entry.Outcome == PerformanceOutcome.Failed)
        {
            iconKey = "IconCloseSmall";
            text = entry.Summary?.Failure == FailureKind.Timeout
                ? L10n.Get("Performance.StatusTimeout")
                : L10n.Get("Performance.OutcomeFailed");
            bg = "DangerSoft";
            fg = "DangerText";
        }
        else
        {
            text = EnumText(entry.Outcome);
        }

        var label = new TextBlock
        {
            Text = text,
            FontSize = 11.5,
            FontWeight = FontWeight.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        };
        BindBrush(label, TextBlock.ForegroundProperty, fg);

        Control content = label;
        if (iconKey is not null && this.FindResource(iconKey) is Geometry geometry)
        {
            var path = new Avalonia.Controls.Shapes.Path
            {
                Data = geometry,
                StrokeThickness = 1.75,
                StrokeLineCap = PenLineCap.Round,
                StrokeJoin = PenLineJoin.Round
            };
            BindBrush(path, Shape.StrokeProperty, fg);
            var canvas = new Canvas { Width = 16, Height = 16, Children = { path } };
            var icon = new Viewbox { Width = 11, Height = 11, VerticalAlignment = VerticalAlignment.Center, Child = canvas };
            content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 4,
                VerticalAlignment = VerticalAlignment.Center,
                Children = { icon, label }
            };
        }

        var pill = new Border
        {
            CornerRadius = new CornerRadius(999),
            Padding = new Thickness(9, 2),
            VerticalAlignment = VerticalAlignment.Center,
            Child = content
        };
        BindBrush(pill, Border.BackgroundProperty, bg);
        return pill;
    }

    internal void SelectRecord(Guid id)
    {
        selected = id;
        if (recent.Length > 0)
        {
            int idx = Array.FindIndex(recent, e => e.Id == id);
            if (idx >= 0) page = idx / 4;
        }
        RenderRecent();
        RenderDetails();
    }

    void RenderDetails()
    {
        var entry = recent.FirstOrDefault(e => e.Id == selected);
        Details.IsVisible = entry is not null;
        if (entry is null) return;

        var s = entry.Summary;
        var cfg = entry.Record.Configuration;
        DetailTitle.Text = L10n.Format("Performance.DetailHeading", FormatRowTime(entry.Record.At));
        DetailOperationId.Text = L10n.Format("Performance.OperationShort", entry.Id.ToString("N")[..8]);
        ToolTip.SetTip(DetailOperationId, entry.Id.ToString());
        DetailModel.Text = cfg.CorrectionModel is { } cm ? cfg.Model + " / " + cm : cfg.Model;

        int? httpStatus = s?.Recognition.FirstOrDefault(r => r.HttpStatus is not null)?.HttpStatus;
        DetailHttpStatus.Text = L10n.Format("Performance.HttpStatus",
            httpStatus?.ToString(CultureInfo.InvariantCulture) ?? L10n.Get("Performance.Missing"));

        // For streaming attempts, FirstResultWait occurs while the user is still speaking and is not part
        // of the post-stop wait axis; render it as a standalone leading metric without a proportional bar slice.
        (string Label, double? Ms, string? BrushKey)[] stageItems = cfg.Streaming
            ? [
                (L10n.Get("Performance.StageLabelFirstResult"), entry.FirstResultWait, null),
                (L10n.Get("Performance.StageLabelFinish"), entry.RecognitionWait, "Accent"),
                (L10n.Get("Performance.StageLabelPolish"), entry.CorrectionWait, "StagePolish"),
                (L10n.Get("Performance.StageLabelInput"), entry.DeliveryWait, "StageDelivery")
            ]
            : [
                (L10n.Get("Performance.StageLabelAudio"), s?.PressToFirstAudioMs, "StageAudio"),
                (L10n.Get("Performance.StageLabelAsr"), entry.RecognitionWait, "Accent"),
                (L10n.Get("Performance.StageLabelPolish"), entry.CorrectionWait, "StagePolish"),
                (L10n.Get("Performance.StageLabelInput"), entry.DeliveryWait, "StageDelivery")
            ];

        DetailStageBar.Children.Clear();
        DetailStageBar.ColumnDefinitions.Clear();
        double totalMs = stageItems.Sum(i => i.BrushKey is not null && i.Ms is { } m && double.IsFinite(m) && m > 0 ? m : 0);
        if (totalMs > 0)
        {
            int col = 0;
            foreach (var stage in stageItems)
            {
                if (stage.BrushKey is null || stage.Ms is not { } m || !double.IsFinite(m) || m <= 0) continue;
                double visualWeight = Math.Max(m, totalMs * 0.045);
                DetailStageBar.ColumnDefinitions.Add(new ColumnDefinition(visualWeight, GridUnitType.Star));
                var block = new Border();
                BindBrush(block, Border.BackgroundProperty, stage.BrushKey);
                ToolTip.SetTip(block, L10n.Format("Performance.Metric", stage.Label, ShortMsSeconds(stage.Ms)));
                Grid.SetColumn(block, col++);
                DetailStageBar.Children.Add(block);
            }
        }

        DetailStageGrid.Children.Clear();
        for (int i = 0; i < stageItems.Length; i++)
        {
            if (i > 0)
            {
                var sep = new Border { Width = 1, Margin = new Thickness(0, 2) };
                BindBrush(sep, Border.BackgroundProperty, "Line");
                Grid.SetColumn(sep, i * 2 - 1);
                DetailStageGrid.Children.Add(sep);
            }

            var item = stageItems[i];
            if (item.BrushKey is { } brushKey)
            {
                var dot = new Ellipse { Width = 8, Height = 8, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) };
                BindBrush(dot, Shape.FillProperty, brushKey);

                var title = new TextBlock { Text = item.Label, FontSize = 12, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
                var head = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*") };
                head.Children.Add(dot);
                Grid.SetColumn(title, 1);
                head.Children.Add(title);

                var val = new TextBlock
                {
                    Text = ShortMsSeconds(item.Ms),
                    FontSize = 12.5,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(14, 2, 0, 0)
                };
                BindBrush(val, TextBlock.ForegroundProperty, "Secondary");

                var cell = new StackPanel
                {
                    Spacing = 2,
                    Margin = new Thickness(i == 0 ? 0 : 12, 0, i == stageItems.Length - 1 ? 0 : 8, 0)
                };
                cell.Children.Add(head);
                cell.Children.Add(val);
                Grid.SetColumn(cell, i * 2);
                DetailStageGrid.Children.Add(cell);
            }
            else
            {
                var title = new TextBlock
                {
                    Text = item.Label,
                    FontSize = 11.5,
                    FontWeight = FontWeight.SemiBold,
                    TextWrapping = TextWrapping.Wrap
                };
                BindBrush(title, TextBlock.ForegroundProperty, "AccentText");

                var val = new TextBlock
                {
                    Text = ShortMsSeconds(item.Ms),
                    FontSize = 12.5,
                    FontWeight = FontWeight.SemiBold,
                    TextWrapping = TextWrapping.Wrap
                };
                BindBrush(val, TextBlock.ForegroundProperty, "Ink");

                var standalone = new Border
                {
                    CornerRadius = new CornerRadius(8),
                    BorderThickness = new Thickness(1),
                    Padding = new Thickness(9, 4),
                    Margin = new Thickness(i == 0 ? 0 : 12, 0, i == stageItems.Length - 1 ? 0 : 8, 0),
                    Child = new StackPanel { Spacing = 1, Children = { title, val } }
                };
                BindBrush(standalone, Border.BackgroundProperty, "Selected");
                BindBrush(standalone, Border.BorderBrushProperty, "SelectedBorder");
                Grid.SetColumn(standalone, i * 2);
                DetailStageGrid.Children.Add(standalone);
            }
        }

        double? endWait = entry.FinishWait ?? entry.Stage(AttemptStage.StopRequested, entry.DeliveryEnd);
        string deliveryText = s?.DeliveryReason is { } reason && Enum.TryParse<InputReason>(reason, out var parsed)
            ? EnumText(parsed)
            : L10n.Get("Performance.Missing");
        string contextState = L10n.Get(cfg.ContextEnhancement ? "Performance.On" : "Performance.Off");
        DetailFooter.Text = L10n.Format("Performance.DetailSummaryFooter", Seconds(endWait), deliveryText, contextState);

        // Full structured diagnostic text preserved for clipboard troubleshooting and timeline inspection.
        var lines = new List<string>
        {
            L10n.Format("Performance.Operation", entry.Id),
            ConfigurationText(cfg),
            L10n.Format("Performance.Builds", entry.Record.Build),
            L10n.Format("Performance.DetailResult", EnumText(entry.Outcome), s is null ? L10n.Get("Performance.Missing") : EnumText(s.Failure)),
            Metric("Performance.Startup", s?.PressToFirstAudioMs),
            Metric("Performance.FirstResult", entry.FirstResultWait),
            Metric("Performance.EndWait", endWait),
            Metric("Performance.RecognitionWait", entry.RecognitionWait),
            Metric("Performance.CorrectionWait", entry.CorrectionWait),
            Metric("Performance.DeliveryWait", entry.DeliveryWait),
            L10n.Format("Performance.Delivery", deliveryText, s?.Correction is { } correction ? EnumText(correction) : L10n.Get("Performance.Missing"))
        };
        if (s is not null)
        {
            lines.Add(L10n.Format("Performance.Tasks", s.Tasks, s.Recognition.Count));
            foreach (var task in s.Recognition)
            {
                lines.Add(L10n.Format("Performance.Request",
                    task.RequestId ?? task.TaskId,
                    task.HttpStatus?.ToString(CultureInfo.InvariantCulture) ?? L10n.Get("Performance.Missing"),
                    Seconds(task.RequestedMs is { } start && task.ResultMs is { } end ? end - start : null),
                    Seconds(task.UploadFinishedMs is { } sent && task.ResultMs is { } result ? result - sent : null)));
            }
            if (s.CorrectionRequestId is { } request) lines.Add(L10n.Format("Performance.CorrectionRequest", request));
            lines.Add(L10n.Get("Performance.Timeline"));
            foreach (var stage in s.Stages.OrderBy(pair => pair.Value))
                lines.Add(L10n.Format("Performance.TimelineRow", Seconds(stage.Value), EnumText(stage.Key)));
        }
        DetailText.Text = string.Join("\n", lines);
        RawDetailPanel.IsVisible = rawDetailExpanded;
        UpdateRawDetailToggleText();
    }

    void UpdateRawDetailToggleText()
    {
        ToggleRawDetailButton.Content = L10n.Get(rawDetailExpanded ? "Performance.HideTimeline" : "Performance.ShowTimeline");
    }

    void ToggleRawDetail_Click(object? sender, RoutedEventArgs e)
    {
        rawDetailExpanded = !rawDetailExpanded;
        RawDetailPanel.IsVisible = rawDetailExpanded;
        UpdateRawDetailToggleText();
    }

    async void CopyDetail_Click(object? sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(DetailText.Text) || TopLevel.GetTopLevel(this) is not { } top) return;
        try
        {
            await app.Copy(top, DetailText.Text);
            FeedbackRequested?.Invoke(() => L10n.Get("Performance.DetailCopied"), false);
        }
        catch (Exception)
        {
            FeedbackRequested?.Invoke(() => L10n.Get("HistoryView.ClipboardBusy"), true);
        }
    }

    string FormatRowTime(DateTimeOffset at)
    {
        var local = at.LocalDateTime;
        if (local.Date == app.Today) return local.ToString("HH:mm", CultureInfo.InvariantCulture);
        if (local.Date == app.Today.AddDays(-1)) return L10n.Format("Performance.YesterdayTime", local.ToString("HH:mm", CultureInfo.InvariantCulture));
        return local.ToString("MM/dd HH:mm", CultureInfo.InvariantCulture);
    }

    static string ModeBadgeLabel(AttemptConfiguration c)
        => c.Streaming ? L10n.Get("Performance.ModeStreaming")
            : c.Polish ? L10n.Get("Performance.ModeBatchPolish")
            : L10n.Get("Performance.ModeBatch");

    static string ConfigurationSummaryLine(AttemptConfiguration c)
    {
        string models = c.CorrectionModel is { } cm ? c.Model + " / " + cm : c.Model;
        return L10n.Format("Performance.GroupSummary", models, EnumText(c.Strategy),
            c.CredentialRevision?.ToString("N")[..8] ?? L10n.Get("Performance.Unknown"));
    }

    void BindBrush(AvaloniaObject target, AvaloniaProperty property, string resourceKey)
        => target.Bind(property, this.GetResourceObservable(resourceKey));

    static string EnumText(Enum value) => L10n.Get(value switch
    {
        PerformanceOutcome.Completed => "Performance.OutcomeCompleted",
        PerformanceOutcome.Failed => "Performance.OutcomeFailed",
        PerformanceOutcome.Cancelled => "Performance.OutcomeCancelled",
        PerformanceOutcome.Active => "Performance.OutcomeActive",
        PerformanceOutcome.Incomplete => "Performance.OutcomeIncomplete",
        FailureKind.None => "Performance.FailureNone",
        FailureKind.Cancelled => "Performance.FailureCancelled",
        FailureKind.Timeout => "Performance.FailureTimeout",
        FailureKind.Transport => "Performance.FailureTransport",
        FailureKind.Delivery => "Performance.FailureDelivery",
        FailureKind.Other => "Performance.FailureOther",
        InputReason.None => "Performance.InputNone",
        InputReason.ShortcutHeld => "Performance.InputShortcutHeld",
        InputReason.NoTarget => "Performance.InputNoTarget",
        InputReason.OwnApplication => "Performance.InputOwnApplication",
        InputReason.TargetClosed => "Performance.InputTargetClosed",
        InputReason.TargetChanged => "Performance.InputTargetChanged",
        InputReason.RestrictedTarget => "Performance.InputRestrictedTarget",
        InputReason.ClipboardChanged => "Performance.InputClipboardChanged",
        InputReason.ClipboardSnapshotFailed => "Performance.InputClipboardSnapshotFailed",
        InputReason.ClipboardBusy => "Performance.InputClipboardBusy",
        InputReason.PasteRejected => "Performance.InputPasteRejected",
        InputReason.PasteDispatched => "Performance.InputPasteDispatched",
        InputReason.RetryCard => "Performance.InputRetryCard",
        InputReason.Streaming => "Performance.InputStreaming",
        InputReason.StreamingFallback => "Performance.InputStreamingFallback",
        InputReason.InputException => "Performance.InputInputException",
        CorrectionOutcome.Success => "Performance.CorrectionSuccess",
        CorrectionOutcome.Timeout => "Performance.CorrectionTimeout",
        CorrectionOutcome.HttpFailure => "Performance.CorrectionHttpFailure",
        CorrectionOutcome.TransportFailure => "Performance.CorrectionTransportFailure",
        CorrectionOutcome.InvalidResponse => "Performance.CorrectionInvalidResponse",
        CorrectionOutcome.Cancelled => "Performance.CorrectionCancelled",
        AttemptStage.Started => "Performance.StageStarted",
        AttemptStage.Connected => "Performance.StageConnected",
        AttemptStage.Stopped => "Performance.StageStopped",
        AttemptStage.Recognized => "Performance.StageRecognized",
        AttemptStage.Failed => "Performance.StageFailed",
        AttemptStage.AudioStopped => "Performance.StageAudioStopped",
        AttemptStage.HistoryHandled => "Performance.StageHistoryHandled",
        AttemptStage.ResourcesReleased => "Performance.StageResourcesReleased",
        AttemptStage.DeliveryFinished => "Performance.StageDeliveryFinished",
        AttemptStage.Finished => "Performance.StageFinished",
        AttemptStage.CorrectionStarted => "Performance.StageCorrectionStarted",
        AttemptStage.CorrectionFinished => "Performance.StageCorrectionFinished",
        AttemptStage.Candidate => "Performance.StageCandidate",
        AttemptStage.Confirmed => "Performance.StageConfirmed",
        AttemptStage.MicrophoneOpening => "Performance.StageMicrophoneOpening",
        AttemptStage.MicrophoneStarted => "Performance.StageMicrophoneStarted",
        AttemptStage.FirstAudio => "Performance.StageFirstAudio",
        AttemptStage.CancelRequested => "Performance.StageCancelRequested",
        AttemptStage.CleanupStarted => "Performance.StageCleanupStarted",
        AttemptStage.RecognitionStarted => "Performance.StageRecognitionStarted",
        AttemptStage.DeliveryStarted => "Performance.StageDeliveryStarted",
        AttemptStage.PasteDispatched => "Performance.InputPasteDispatched",
        AttemptStage.StopRequested => "Performance.StageStopRequested",
        AttemptStage.FirstResult => "Performance.StageFirstResult",
        RecognitionStrategy.Unknown => "Performance.StrategyUnknown",
        RecognitionStrategy.Batch => "Performance.StrategyBatch",
        RecognitionStrategy.Continuous => "Performance.StrategyContinuous",
        RecognitionStrategy.Sentences => "Performance.StrategySentences",
        _ => throw new ArgumentOutOfRangeException(nameof(value))
    });

    static string ShortBuild(string build) => build.Length <= 24 ? build : build[..24];
    static string Seconds(double? ms) => ms is { } value && double.IsFinite(value) && value >= 0
        ? L10n.Format("Performance.Seconds", (value / 1000).ToString("0.00", L10n.Culture))
        : L10n.Get("Performance.Missing");
    static string ShortAudioSeconds(double? seconds) => seconds is { } value && double.IsFinite(value) && value >= 0
        ? L10n.Format("Performance.ShortSeconds", value.ToString("0.0", L10n.Culture))
        : L10n.Get("Performance.Missing");
    static string ShortMsSeconds(double? ms) => ms is { } value && double.IsFinite(value) && value >= 0
        ? L10n.Format("Performance.ShortSeconds", (value / 1000).ToString("0.00", L10n.Culture))
        : L10n.Get("Performance.Missing");
    static string Metric(string label, double? value) => L10n.Format("Performance.Metric", L10n.Get(label), Seconds(value));
    static string ConfigurationText(AttemptConfiguration c) => L10n.Format("Performance.Configuration",
        c.CorrectionModel is { } correctionModel ? c.Model + " / " + correctionModel : c.Model,
        EnumText(c.Strategy), L10n.Get(c.Polish ? "Performance.On" : "Performance.Off"),
        L10n.Get(c.ContextEnhancement ? "Performance.On" : "Performance.Off"),
        c.CredentialRevision?.ToString("N")[..8] ?? L10n.Get("Performance.Unknown"));

    static TextBlock SecondaryText(string value)
    {
        var text = new TextBlock { Text = value, TextWrapping = TextWrapping.Wrap, FontSize = 12 };
        text.Classes.Add("secondary");
        return text;
    }

    async void Refresh_Click(object? sender, RoutedEventArgs e) => await RefreshAsync();
    void Previous_Click(object? sender, RoutedEventArgs e) { page--; RenderRecent(); }
    void Next_Click(object? sender, RoutedEventArgs e) { page++; RenderRecent(); }
    void Clear_Click(object? sender, RoutedEventArgs e)
    {
        ClearConfirmation.IsVisible = true;
        Dispatcher.UIThread.Post(() => ClearConfirmation.BringIntoView(), DispatcherPriority.Loaded);
    }
    void CancelClear_Click(object? sender, RoutedEventArgs e) => ClearConfirmation.IsVisible = false;
    async void ConfirmClear_Click(object? sender, RoutedEventArgs e) => await ClearAsync();

    internal async Task ClearAsync()
    {
        if (clearing || !app.CanChangeData || app.SettingsActivity != SettingsActivity.None) return;
        clearing = true;
        generation++;
        loading = false;
        app.BeginDataTransfer();
        UpdateButtons();
        try
        {
            snapshot = await app.ReadPerformance(true);
            selected = null;
            statusKey = "Performance.Cleared";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or TimeoutException)
        {
            statusKey = "Performance.ClearFailed";
        }
        finally
        {
            ClearConfirmation.IsVisible = false;
            app.EndDataTransfer();
            clearing = false;
            if (active) Render();
            UpdateButtons();
        }
    }

    async void Export_Click(object? sender, RoutedEventArgs e)
    {
        if (Export is null || !ExportButton.IsEnabled) return;
        var (result, failed) = await Export();
        if (active)
        {
            statusKey = failed ? "Diagnostics.Failed" : result is null ? null : result.Complete ? "Diagnostics.Saved" : "Diagnostics.Incomplete";
            ShowStatus();
        }
    }
}
