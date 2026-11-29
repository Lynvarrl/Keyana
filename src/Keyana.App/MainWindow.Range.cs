using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Keyana.App.Controls;
using Keyana.Core;
using Keyana.Storage;

namespace Keyana.App;

public partial class MainWindow
{
    private async void PresetChip_Checked(object sender, RoutedEventArgs eventArgs)
    {
        if (!_uiReady || sender is not RadioButton { Tag: string tag } ||
            !Enum.TryParse<TimeRangePreset>(tag, out var preset))
        {
            return;
        }

        // 「自定义」不在这里应用：它由 Click 事件展开日历，等用户点「应用」后再切换区间。
        if (preset == TimeRangePreset.Custom)
        {
            return;
        }

        if (preset == _activeRangePreset && _selectedRange is not null)
        {
            return;
        }

        _activeRangePreset = preset;
        RangeValidationText.Text = string.Empty;
        await ApplyActivePresetAsync();
    }

    private void CustomChip_Click(object sender, RoutedEventArgs eventArgs)
    {
        if (_uiReady)
        {
            OverviewRangePicker.Open();
        }
    }

    private async void OverviewRangePicker_RangeApplied(object? sender, EventArgs eventArgs)
    {
        _customRangeInput = (OverviewRangePicker.RangeStart, OverviewRangePicker.RangeEnd);
        var range = ResolveCustomRange(_customRangeInput.Value);

        if (range.EndUtc <= range.StartUtc)
        {
            RangeValidationText.Text = "结束时间必须晚于开始时间。";
            return;
        }

        _activeRangePreset = TimeRangePreset.Custom;
        SelectPresetChip(TimeRangePreset.Custom);
        _selectedRange = range;
        // 10 分钟吸附会把 12:41 扩到 12:50，把按钮文字同步成真实查询范围，避免两处对不上。
        SyncRangePicker(range);
        RangeValidationText.Text = string.Empty;
        await RefreshSelectedRangeAsync(force: true);
    }

    private void SelectPresetChip(TimeRangePreset preset)
    {
        var chip = preset switch
        {
            TimeRangePreset.Today => PresetChipToday,
            TimeRangePreset.Yesterday => PresetChipYesterday,
            TimeRangePreset.Recent10 => PresetChipRecent10,
            TimeRangePreset.Recent7Days => PresetChipRecent7Days,
            TimeRangePreset.Recent30Days => PresetChipRecent30Days,
            TimeRangePreset.All => PresetChipAll,
            _ => PresetChipCustom,
        };

        if (chip.IsChecked != true)
        {
            chip.IsChecked = true;
        }
    }

    private async Task ApplyActivePresetAsync()
    {
        if (_activeRangePreset == TimeRangePreset.Custom)
        {
            // 自定义区间必须回到用户原始输入重算；ForPreset(Custom) 现在会直接抛错，
            // 避免切换吸附时又被悄悄改成「今天」。
            if (_customRangeInput is not { } input)
            {
                return;
            }

            var custom = ResolveCustomRange(input);
            if (custom.EndUtc <= custom.StartUtc)
            {
                return;
            }

            _selectedRange = custom;
            SyncRangePicker(custom);
            await RefreshSelectedRangeAsync(force: true);
            return;
        }

        if (_repository is null && _activeRangePreset == TimeRangePreset.All)
        {
            return;
        }

        var range = await ResolvePresetRangeAsync(_activeRangePreset);
        _selectedRange = range;
        SyncRangePicker(range);
        await RefreshSelectedRangeAsync(force: true);
    }

    private (long StartUtc, long EndUtc) ResolveCustomRange((DateTime Start, DateTime End) input) =>
        TimeRangeCalculator.ForCustom(input.Start, input.End, _settings?.SnapToTenMinutes ?? true);

    private async Task<(long StartUtc, long EndUtc)> ResolvePresetRangeAsync(TimeRangePreset preset)
    {
        // 只有「全部」需要读库拿历史边界，其余预设是纯计算，交给 TimeRangeCalculator。
        StoredDataRange? storedRange = null;
        if (preset == TimeRangePreset.All && _repository is not null)
        {
            storedRange = await _repository.GetDataRangeAsync(_lifetimeCancellation.Token);
        }

        return TimeRangeCalculator.ForPreset(preset, DateTimeOffset.Now, storedRange);
    }

    private void SyncRangePicker((long StartUtc, long EndUtc) range)
    {
        if (!_uiReady || OverviewRangePicker.IsEditorOpen)
        {
            return;
        }

        OverviewRangePicker.SetRangeUtc(range.StartUtc, range.EndUtc);
    }

    private async Task RefreshSelectedRangeAsync(bool force = false)
    {
        if (_heatmapRefreshRunning || _repository is null || _selectedRange is not { } range)
        {
            return;
        }

        if (!force && _lastHeatmapUiRefresh != DateTimeOffset.MinValue)
        {
            return;
        }

        _heatmapRefreshRunning = true;
        try
        {
            var storedCounts = new ulong[KeyCatalog.Count];
            var storedTimeCounts = new ulong[TimeOfDayTimelineControl.SegmentCount];
            var liveSnapshot = _recorder?.GetCurrentSnapshot();
            if (liveSnapshot is not null &&
                liveSnapshot.BucketStartUtc >= range.StartUtc &&
                liveSnapshot.BucketStartUtc < range.EndUtc)
            {
                await AccumulateStoredRangeAsync(range.StartUtc, liveSnapshot.BucketStartUtc, storedCounts);
                await AccumulateStoredTimeRangeAsync(range.StartUtc, liveSnapshot.BucketStartUtc, storedTimeCounts);
                await AccumulateStoredRangeAsync(
                    liveSnapshot.BucketStartUtc + TimeBuckets.MinuteSeconds,
                    range.EndUtc,
                    storedCounts);
                await AccumulateStoredTimeRangeAsync(
                    liveSnapshot.BucketStartUtc + TimeBuckets.MinuteSeconds,
                    range.EndUtc,
                    storedTimeCounts);
                _selectedLiveBucketStart = liveSnapshot.BucketStartUtc;
                _lastLiveCounts = (uint[])liveSnapshot.Counts.Clone();
            }
            else
            {
                await AccumulateStoredRangeAsync(range.StartUtc, range.EndUtc, storedCounts);
                await AccumulateStoredTimeRangeAsync(range.StartUtc, range.EndUtc, storedTimeCounts);
                _selectedLiveBucketStart = null;
                _lastLiveCounts = null;
            }

            _selectedStoredCounts = storedCounts;
            _selectedStoredTimeCounts = storedTimeCounts;
            // 分钟级时段缓存跟着范围走：范围一变就作废，需要时再取一次。
            // 十分钟汇总拼不出来的档位才要这份数据，默认路径不额外查库。
            _timelineMinuteTotals = null;
            _timelineMinuteStartUtc = null;
            if (NeedsTimelineMinuteData)
            {
                await EnsureTimelineMinutesAsync(force: true);
            }
            // 距离与次数分开取：次数走十分钟汇总拼装，距离只能逐分钟求和，
            // 而且必须按同一条「实时分钟不重复计」的切分方式来查。
            _selectedStoredWheelDistance = await QueryStoredWheelDistanceAsync(range, liveSnapshot);
            SetLiveWheelDistance(liveSnapshot);
            var displayCounts = (ulong[])storedCounts.Clone();
            var displayTimeCounts = (ulong[])storedTimeCounts.Clone();
            if (liveSnapshot is not null && _selectedLiveBucketStart == liveSnapshot.BucketStartUtc)
            {
                AddCounts(displayCounts, liveSnapshot.Counts);
                AddLiveTimeCount(displayTimeCounts, liveSnapshot);
            }

            ApplySelectedCounts(displayCounts, displayTimeCounts);
            await RefreshRangeMetricsAsync(range);
            await RefreshActivityUiAsync();
            var pressedKeys = _counter.GetSnapshot().PressedKeys;
            RenderHeatmap(pressedKeys);
            HeatmapRangeText.Text = FormatRange(range);
            HeatmapUpdatedText.Text = $"更新于 {DateTime.Now:HH:mm:ss}";
            _lastHeatmapUiRefresh = DateTimeOffset.UtcNow;
        }
        catch (OperationCanceledException) when (_isClosing)
        {
        }
        catch (Exception exception)
        {
            if (!_isClosing)
            {
                RangeValidationText.Text = $"查询失败：{exception.Message}";
            }
        }
        finally
        {
            _heatmapRefreshRunning = false;
        }
    }

    private async Task RefreshRangeMetricsAsync((long StartUtc, long EndUtc) range)
    {
        if (_repository is null)
        {
            return;
        }

        var daily = await _repository.QueryDailyUsageAsync(
            range.StartUtc,
            range.EndUtc,
            TimeZoneInfo.Local,
            _lifetimeCancellation.Token);

        _rangeActiveMinutes = daily.TotalActiveMinutes;
        UpdateDurationTexts();
    }

    /// <summary>
    /// 主统计范围每两秒会刷新一次，但每日活跃区间是独立的，没必要跟着重扫一遍几十天的
    /// 分钟数据：只把「与主范围重合的日期」重画一遍即可。数据本身按低频节奏刷新，
    /// 保证跨天或长时间挂机后柱子仍然是最新的。
    /// </summary>
    private async Task RefreshActivityUiAsync()
    {
        if (DateTimeOffset.UtcNow - _lastActivityUiRefresh < TimeSpan.FromSeconds(60))
        {
            var (start, end) = SelectedRangeLocalDates();
            ActivityStrip.SetHighlight(start, end);
            SyncDailyDetail();
            return;
        }

        await RefreshActivityMetricsAsync();
    }

    /// <summary>
    /// 每日活跃区间的指标与柱状图。这个区间独立于主统计范围：
    /// 主范围只有一天时，「活跃天数」仍然应该看近 30 天，否则永远是 0 或 1。
    /// </summary>
    private async Task RefreshActivityMetricsAsync()
    {
        if (_repository is null)
        {
            return;
        }

        // 相对预设跟着当前时钟走：页面停留过夜后，「近 30 天」不能还停在昨天的窗口。
        if (_activityPreset != TimeRangePreset.Custom)
        {
            var presetRange = await ResolvePresetRangeAsync(_activityPreset);
            _activityRange = presetRange;
            if (!ActivityRangePicker.IsEditorOpen)
            {
                ActivityRangePicker.SetRangeUtc(presetRange.StartUtc, presetRange.EndUtc);
            }
        }

        if (_activityRange is not { } range)
        {
            return;
        }

        var daily = await _repository.QueryDailyUsageAsync(
            range.StartUtc,
            range.EndUtc,
            TimeZoneInfo.Local,
            _lifetimeCancellation.Token);

        // 区间名统一走 TimeRangeLabels：范围写「日」，数量写「天」。
        // 「全部」把实际覆盖的自然日数一起写出来，否则两块卡片的副标题只有「全部」。
        var label = TimeRangeLabels.ForPreset(_activityPreset, daily.DayCount);
        ActiveDaysText.Text = daily.ActiveDays.ToString("N0");
        FireDaysText.Text = daily.FireDays.ToString("N0");
        ActiveDaysHintText.Text = $"{label} · ≥325 次/天";
        FireDaysHintText.Text = $"{label} · ≥7999 次/天";

        // 区间很长时只画最后若干天，否则会生成几千根柱子，既慢又看不清。
        var days = daily.Days;
        var shown = days.Count > MaxActivityBars ? days.Skip(days.Count - MaxActivityBars).ToArray() : days;
        var highlight = SelectedRangeLocalDates();
        ActivityStrip.SetData(shown, highlight.Start, highlight.End);
        SyncDailyDetail();
        ActivitySummaryText.Text = shown.Count == 0
            ? "所选区间暂无数据"
            : days.Count > MaxActivityBars
                ? $"最近 {MaxActivityBars} 天（共 {days.Count} 天）"
                : $"{shown[0].Date:MM-dd} — {shown[^1].Date:MM-dd} · 共 {shown.Count} 天";
        _lastActivityUiRefresh = DateTimeOffset.UtcNow;
    }

    /// <summary>柱宽再窄就看不清了，超出这个天数只展示最近的一段。</summary>
    private const int MaxActivityBars = 120;

    private void InitializeActivityDefaults()
    {
        var range = TimeRangeCalculator.ForPreset(TimeRangePreset.Recent30Days, DateTimeOffset.Now);
        _activityRange = range;
        ActivityRangePicker.SetRangeUtc(range.StartUtc, range.EndUtc);
        ActivitySummaryText.Text = $"{FormatRangeShort(range)} · 每日活跃区间";
    }

    private async void ActivityPresetChip_Checked(object sender, RoutedEventArgs eventArgs)
    {
        if (!_uiReady || sender is not RadioButton { Tag: string tag } ||
            !Enum.TryParse<TimeRangePreset>(tag, out var preset))
        {
            return;
        }

        if (preset == TimeRangePreset.Custom)
        {
            return;
        }

        if (preset == _activityPreset && _activityRange is not null)
        {
            return;
        }

        var range = await ResolvePresetRangeAsync(preset);
        _activityPreset = preset;
        _activityRange = range;
        ActivityRangePicker.SetRangeUtc(range.StartUtc, range.EndUtc);
        await RefreshActivityMetricsAsync();
    }

    private void ClearActivityPresetChips()
    {
        foreach (var chip in new[] { ActivityPresetChipRecent30Days, ActivityPresetChipRecent90Days, ActivityPresetChipAll })
        {
            chip.IsChecked = false;
        }
    }

    private async void ActivityRangePicker_RangeApplied(object? sender, EventArgs eventArgs)
    {
        _customActivityInput = (ActivityRangePicker.RangeStart, ActivityRangePicker.RangeEnd);
        await ApplyActivityCustomRangeAsync();
    }

    private async Task ApplyActivityCustomRangeAsync()
    {
        if (_customActivityInput is not { } input)
        {
            return;
        }

        var range = ResolveCustomRange(input);
        if (range.EndUtc <= range.StartUtc)
        {
            return;
        }

        _activityRange = range;
        _activityPreset = TimeRangePreset.Custom;
        ClearActivityPresetChips();
        ActivityRangePicker.SetRangeUtc(range.StartUtc, range.EndUtc);
        await RefreshActivityMetricsAsync();
    }

    private (DateOnly? Start, DateOnly? End) SelectedRangeLocalDates()
    {
        if (_selectedRange is not { } range)
        {
            return (null, null);
        }

        return (
            DateOnly.FromDateTime(DateTimeOffset.FromUnixTimeSeconds(range.StartUtc).ToLocalTime().DateTime),
            DateOnly.FromDateTime(DateTimeOffset.FromUnixTimeSeconds(range.EndUtc - 1).ToLocalTime().DateTime));
    }

    private void UsageDurationCard_MouseLeftButtonDown(object sender, System.Windows.Input.MouseButtonEventArgs eventArgs)
    {
        if (eventArgs.ClickCount != 2)
        {
            return;
        }

        _durationUsesDays = !_durationUsesDays;
        UpdateDurationTexts();
        eventArgs.Handled = true;
    }

    private void UpdateDurationTexts()
    {
        UsageDurationText.Text = FormatDuration(_rangeActiveMinutes, _durationUsesDays);
        AnalysisDurationText.Text = FormatDuration(_analysisActiveMinutes, _durationUsesDays);
        UsageDurationHintText.Text = BuildUsageHint(_selectedRange, _rangeActiveMinutes);
        AnalysisDurationHintText.Text = BuildUsageHint(_analysisRange, _analysisActiveMinutes);
    }

    /// <summary>
    /// 卡片副标题：已选＝所选范围本身的时长，百分比＝这段时间里有多少分钟真的在输入。
    /// 例如「已选30d · 12.3%」；单位跟主数值一起双击切换。
    /// </summary>
    private string BuildUsageHint((long StartUtc, long EndUtc)? range, int activeMinutes)
    {
        if (range is not { } value || value.EndUtc <= value.StartUtc)
        {
            return "已选0h · 0%";
        }

        var totalMinutes = (int)Math.Max(0, (value.EndUtc - value.StartUtc) / 60);
        var percent = totalMinutes == 0 ? 0d : activeMinutes * 100d / totalMinutes;
        return $"已选{FormatDuration(totalMinutes, _durationUsesDays)} · {percent.ToString("0.#", CultureInfo.CurrentCulture)}%";
    }

    private bool RefreshLiveSelectedCounts()
    {
        if (_recorder is null || _selectedRange is not { } range || _selectedLiveBucketStart is null)
        {
            return false;
        }

        var liveSnapshot = _recorder.GetCurrentSnapshot();
        if (liveSnapshot.BucketStartUtc != _selectedLiveBucketStart)
        {
            _ = RefreshStorageUiAsync(force: true);
            return false;
        }

        if (liveSnapshot.BucketStartUtc < range.StartUtc || liveSnapshot.BucketStartUtc >= range.EndUtc)
        {
            return false;
        }

        // 手势只看计数，距离却每滚一下就变：只要距离变了就得重算展示，
        // 但只有计数变了才需要重画热力图。两条变化分开判断。
        var countsChanged = _lastLiveCounts is null ||
                            !_lastLiveCounts.AsSpan().SequenceEqual(liveSnapshot.Counts);
        var liveDistance = new WheelDistanceTotals(
            liveSnapshot.WheelDistanceUp,
            liveSnapshot.WheelDistanceDown);
        var distanceChanged = liveDistance != _lastLiveWheelDistance;
        if (!countsChanged && !distanceChanged)
        {
            return false;
        }

        _lastLiveCounts = (uint[])liveSnapshot.Counts.Clone();
        _lastLiveWheelDistance = liveDistance;
        var displayCounts = (ulong[])_selectedStoredCounts.Clone();
        var displayTimeCounts = (ulong[])_selectedStoredTimeCounts.Clone();
        AddCounts(displayCounts, liveSnapshot.Counts);
        AddLiveTimeCount(displayTimeCounts, liveSnapshot);
        ApplySelectedCounts(displayCounts, displayTimeCounts);
        return countsChanged;
    }

    private void ApplySelectedCounts(ulong[] sourceCounts, ulong[] timeCounts)
    {
        // 原始计数留给筛选面板显示「每个键实际有多少次」；展示用过滤后的副本。
        // 距离键在这里就清掉：它们承载的是「滚动格数」，不是次数。
        _selectedLegacyWheelDistance = LegacyWheelDistance(sourceCounts);
        _selectedRawCounts = WithoutWheelDistance(sourceCounts);
        var counts = WithoutWheelDistance(KeyFilter.Visible(sourceCounts, _overviewFilter) ?? sourceCounts);
        _selectedCounts = counts;
        _selectedDisplayTimeCounts = timeCounts;
        var totalCount = counts.Aggregate(0UL, (sum, count) => checked(sum + count));
        HeatmapTotalText.Text = $"所选范围总计：{totalCount:N0}";
        RangeTotalText.Text = totalCount.ToString("N0");
        // 指标卡只有一列宽，塞不下「区间 + 已筛选」两段话（会被省略号截掉），
        // 所以筛选标记放在标签上，副标题仍然只写区间。
        RangeTotalLabel.Text = _overviewFilter is null ? "所选范围总输入" : "已筛选 · 总输入";
        RangeTotalHintText.Text = _selectedRange is { } range ? FormatRangeShort(range) : "—";

        // 配列说明跟着数据走：换区间后「哪些没画出来的键有输入」可能变化。
        LayoutHintText.Text = DescribeLayout(HeatmapKeyboard.Layout, sourceCounts);

        var mouseTotal = checked(
            counts[(int)KeyId.MouseLeftButton] +
            counts[(int)KeyId.MouseRightButton] +
            counts[(int)KeyId.MouseMiddleButton] +
            counts[(int)KeyId.MouseXButton1] +
            counts[(int)KeyId.MouseXButton2] +
            // 手势动作是鼠标动作，算进「鼠标输入」；距离不是次数，不参与。
            counts[(int)KeyId.WheelGestureUp] +
            counts[(int)KeyId.WheelGestureDown]);
        MouseTotalText.Text = mouseTotal.ToString("N0");
        MouseShareText.Text = totalCount == 0
            ? "—"
            : $"{mouseTotal * 100d / totalCount:F1}%";

        UpdateWheelMetricsDisplay();

        foreach (var row in _rows)
        {
            row.Count = counts[(int)row.Id];
        }

        if (ActiveOnlyCheckBox.IsChecked == true)
        {
            _rowsView.Refresh();
        }

        UpdateTimelineCaption();
        ApplyTimelineNow();
        RefreshTimelineDetailData();
        // 分钟级档位的数据会过期（新的一分钟已落盘）：后台补一次，不阻塞界面。
        if (NeedsTimelineMinuteData && TimelineMinutesStale())
        {
            _ = EnsureTimelineMinutesAsync();
        }

        var peakCount = timeCounts.Max();
        if (peakCount == 0)
        {
            DailyTimelineSummaryText.Text = "暂无输入";
        }
        else
        {
            var peakIndex = Array.IndexOf(timeCounts, peakCount);
            var startMinutes = peakIndex * 10;
            var endMinutes = startMinutes + 10;
            DailyTimelineSummaryText.Text =
                $"峰值 {FormatTimelineTime(startMinutes)}—{FormatTimelineTime(endMinutes)} · {peakCount:N0} 次";
        }
    }

    private static void AddLiveTimeCount(ulong[] destination, MinuteBucketSnapshot snapshot)
    {
        var localTime = DateTimeOffset.FromUnixTimeSeconds(snapshot.BucketStartUtc).ToLocalTime();
        var index = (localTime.Hour * 6) + (localTime.Minute / 10);
        destination[index] = checked(destination[index] + (ulong)snapshot.TotalCount);
    }

    /// <summary>
    /// 查已落盘的滚轮距离。当前这一分钟可能已经被 30 秒自动保存写进库里，
    /// 所以必须和计数一样把它排除在外，再由调用方加上内存里的实时值——
    /// 否则「刚滚完就刷新」会让这一分钟算两遍。
    /// </summary>
    private async Task<WheelDistanceTotals> QueryStoredWheelDistanceAsync(
        (long StartUtc, long EndUtc) range,
        MinuteBucketSnapshot? liveSnapshot)
    {
        if (_repository is null)
        {
            return default;
        }

        if (liveSnapshot is not { } live ||
            live.BucketStartUtc < range.StartUtc || live.BucketStartUtc >= range.EndUtc)
        {
            return await _repository.QueryWheelDistanceAsync(
                range.StartUtc,
                range.EndUtc,
                _lifetimeCancellation.Token);
        }

        var total = default(WheelDistanceTotals);
        if (range.StartUtc < live.BucketStartUtc)
        {
            total += await _repository.QueryWheelDistanceAsync(
                range.StartUtc,
                live.BucketStartUtc,
                _lifetimeCancellation.Token);
        }

        var after = live.BucketStartUtc + TimeBuckets.MinuteSeconds;
        if (after < range.EndUtc)
        {
            total += await _repository.QueryWheelDistanceAsync(
                after,
                range.EndUtc,
                _lifetimeCancellation.Token);
        }

        return total;
    }

    private async Task AccumulateStoredRangeAsync(long startUtc, long endUtc, ulong[] destination)
    {
        if (_repository is null || startUtc >= endUtc)
        {
            return;
        }

        var aggregate = await _repository.QueryAggregateAsync(startUtc, endUtc, _lifetimeCancellation.Token);
        AddCounts(destination, aggregate.Counts);
    }

    private async Task AccumulateStoredTimeRangeAsync(long startUtc, long endUtc, ulong[] destination)
    {
        if (_repository is null || startUtc >= endUtc)
        {
            return;
        }

        var series = await _repository.QueryTenMinuteTotalsAsync(
            startUtc,
            endUtc,
            _lifetimeCancellation.Token);
        foreach (var bucket in series)
        {
            var localTime = DateTimeOffset.FromUnixTimeSeconds(bucket.BucketStartUtc).ToLocalTime();
            var index = (localTime.Hour * 6) + (localTime.Minute / 10);
            destination[index] = checked(destination[index] + bucket.TotalCount);
        }
    }

    private static void AddCounts(ulong[] destination, IReadOnlyList<ulong> source)
    {
        for (var index = 0; index < destination.Length; index++)
        {
            destination[index] = checked(destination[index] + source[index]);
        }
    }

    private static void AddCounts(ulong[] destination, IReadOnlyList<uint> source)
    {
        for (var index = 0; index < destination.Length; index++)
        {
            destination[index] = checked(destination[index] + source[index]);
        }
    }

    private void RenderHeatmap(IReadOnlySet<KeyId> pressedKeys) =>
        HeatmapKeyboard.SetData(
            _selectedCounts,
            pressedKeys,
            _currentScaleMode,
            _currentPalette,
            _keyboardBasis,
            _mouseBasis);

    private void ScaleChip_Checked(object sender, RoutedEventArgs eventArgs)
    {
        if (!_uiReady)
        {
            return;
        }

        _currentScaleMode = sender is RadioButton { Tag: "Linear" }
            ? HeatScaleMode.Linear
            : HeatScaleMode.SquareRoot;
        RenderHeatmap(_counter.GetSnapshot().PressedKeys);
        RenderAppsHeatmap();
    }

    private void PaletteChip_Checked(object sender, RoutedEventArgs eventArgs)
    {
        if (!_uiReady || !_paletteReady)
        {
            return;
        }

        _currentPalette = sender is RadioButton { Tag: "GreenAmber" }
            ? HeatPalette.GreenAmber
            : HeatPalette.BlueMagenta;

        UpdateGradientBar();
        RenderHeatmap(_counter.GetSnapshot().PressedKeys);
        RenderAppsHeatmap();
        ApplyTimelineNow();
        ActivityStrip.SetPalette(_currentPalette);
        AnalysisDailyStrip.SetPalette(_currentPalette);

        if (_settings is not null)
        {
            _settings.HeatPalette = _currentPalette.ToString();
            _ = SaveSettingsAsync();
        }
    }

    private void UpdateGradientBar()
    {
        var brush = new LinearGradientBrush
        {
            StartPoint = new System.Windows.Point(0, 0.5),
            EndPoint = new System.Windows.Point(1, 0.5),
        };

        const int stops = 12;
        for (var step = 0; step <= stops; step++)
        {
            var position = step / (double)stops;
            var color = HeatPaletteColors.GetColor(_currentPalette, step == 0 ? 0UL : 1UL, position);
            brush.GradientStops.Add(new GradientStop(color, position));
        }

        GradientBar.Background = brush;
    }

    private static string FormatTimelineTime(int totalMinutes) =>
        totalMinutes == 24 * 60
            ? "24:00"
            : $"{totalMinutes / 60:00}:{totalMinutes % 60:00}";

    private static string FormatDuration(int minutes, bool useDays)
    {
        if (minutes <= 0)
        {
            return "0h";
        }

        var hours = minutes / 60;
        var rest = minutes % 60;

        // 小时模式始终以小时为最大单位；天模式在不足一天时也用小时，超过才进位。
        if (!useDays || hours < 24)
        {
            return rest == 0 ? $"{hours}h" : $"{hours}h{rest}m";
        }

        var days = hours / 24;
        var remainingHours = hours % 24;
        if (remainingHours == 0)
        {
            return rest == 0 ? $"{days}d" : $"{days}d{rest}m";
        }

        return rest == 0 ? $"{days}d{remainingHours}h" : $"{days}d{remainingHours}h{rest}m";
    }

    private static string FormatRange((long StartUtc, long EndUtc) range)
    {
        var start = DateTimeOffset.FromUnixTimeSeconds(range.StartUtc).ToLocalTime();
        var end = DateTimeOffset.FromUnixTimeSeconds(range.EndUtc).ToLocalTime();
        return $"{start:yyyy-MM-dd HH:mm} — {end:yyyy-MM-dd HH:mm}（结束不含）";
    }

    private static string FormatRangeShort((long StartUtc, long EndUtc) range)
    {
        var start = DateTimeOffset.FromUnixTimeSeconds(range.StartUtc).ToLocalTime();
        var end = DateTimeOffset.FromUnixTimeSeconds(range.EndUtc).ToLocalTime();
        return start.Date == end.Date
            ? $"{start:MM-dd HH:mm} → {end:HH:mm}"
            : $"{start:MM-dd HH:mm} → {end:MM-dd HH:mm}";
    }
}
