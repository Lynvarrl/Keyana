using System.Text;
using System.Windows;
using System.Windows.Controls;
using Keyana.App.Apps;
using Keyana.Core;
using Keyana.Storage;

namespace Keyana.App;

/// <summary>
/// 应用分析页。数据来自 <c>app_minute_buckets</c>，与总览页的全局分钟表完全独立：
/// 这里的「前台时长」是应用在前台的时间，「活跃时长」是其中真正有输入的部分。
/// </summary>
public partial class MainWindow
{
    private static readonly HashSet<KeyId> NoPressedKeys = [];

    /// <summary>采集范围一旦变化就加一，让界面重新征询，而不是沿用旧同意。</summary>
    private const int AppTrackingConsentVersion = 1;

    private ForegroundWindowTracker? _appTracker;
    private (long StartUtc, long EndUtc)? _appsRange;
    private bool _appsRangeClamped;
    private TimeRangePreset _appsPreset = TimeRangePreset.Recent7Days;
    /// <summary>应用列表排序口径：false 按前台时长，true 按活跃时长。仅影响展示，不写设置。</summary>
    private bool _appsSortByActive;
    private (DateTime Start, DateTime End)? _customAppsInput;
    private string? _appsSelectedApp;
    private bool _appsRefreshRunning;
    private bool _appsSuppressSelection;
    private bool _syncingAppsPresetChips;
    private DateTimeOffset _lastAppsUiRefresh = DateTimeOffset.MinValue;
    /// <summary>最近一次画到应用页热力图上的计数，配色/色阶变了要能原样重画。</summary>
    private ulong[]? _appsLastCounts;
    /// <summary>应用页的 24 小时分布（1440 个分钟槽位）。</summary>
    private ulong[]? _appsLastTimeOfDay;
    private IReadOnlyDictionary<string, AppUsage> _appsUsageByKey =
        new Dictionary<string, AppUsage>(StringComparer.Ordinal);
    /// <summary>列表内容的指纹。只有它变了才重建 ItemsSource，避免周期性刷新把滚动位置顶回顶部。</summary>
    private string _appsRowSignature = string.Empty;

    private void InitializeAppsDefaults()
    {
        var range = TimeRangeCalculator.ForPreset(TimeRangePreset.Recent7Days, DateTimeOffset.Now);
        _appsRange = range;
        _appsPreset = TimeRangePreset.Recent7Days;
        AppsRangePicker.SetRangeUtc(range.StartUtc, range.EndUtc);
        UpdateAppsHint();
        UpdateAppsTrackingStatus(unknownMs: 0);
    }

    private async void AppsPresetChip_Checked(object sender, RoutedEventArgs eventArgs)
    {
        if (!_uiReady || _syncingAppsPresetChips || sender is not RadioButton { Tag: string tag } ||
            !Enum.TryParse<TimeRangePreset>(tag, out var preset))
        {
            return;
        }

        await ApplyAppsPresetAsync(preset);
    }

    private async Task ApplyAppsPresetAsync(TimeRangePreset preset)
    {
        _appsPreset = preset;
        await SyncAppsRangeFromPresetAsync();
        await RefreshAppsAsync(force: true);
    }

    private async Task SyncAppsRangeFromPresetAsync()
    {
        var range = TimeRangeCalculator.ForPreset(_appsPreset, DateTimeOffset.Now);
        var clamped = ClampAppsRange(range);
        _appsRange = clamped;

        if (!AppsRangePicker.IsEditorOpen)
        {
            AppsRangePicker.SetRangeUtc(clamped.StartUtc, clamped.EndUtc);
        }

        UpdateAppsHint();
    }

    /// <summary>
    /// 应用页只查分钟表、没有日汇总，跨度超过 90 天会明显变慢。
    /// 超出的部分直接从起点裁掉，并在副标题里说明，而不是静默截断。
    /// </summary>
    private (long StartUtc, long EndUtc) ClampAppsRange((long StartUtc, long EndUtc) range)
    {
        var earliest = TimeBuckets.AlignUp(
            (DateTimeOffset.UtcNow - AppTrackingPolicy.MaxQueryRange).ToUnixTimeSeconds(),
            TimeBuckets.MinuteSeconds);
        if (range.StartUtc >= earliest)
        {
            _appsRangeClamped = false;
            return range;
        }

        _appsRangeClamped = true;
        return (earliest, range.EndUtc);
    }

    private async void AppsRangePicker_RangeApplied(object? sender, EventArgs eventArgs)
    {
        _customAppsInput = (AppsRangePicker.RangeStart, AppsRangePicker.RangeEnd);
        await ApplyAppsCustomRangeAsync();
    }

    private async Task ApplyAppsCustomRangeAsync()
    {
        if (_customAppsInput is not { } input)
        {
            return;
        }

        var range = ClampAppsRange(ResolveCustomRange(input));
        if (range.EndUtc <= range.StartUtc)
        {
            AppsRangeHintText.Text = "结束时间必须晚于开始时间。";
            return;
        }

        _appsRange = range;
        _appsPreset = TimeRangePreset.Custom;
        AppsRangePicker.SetRangeUtc(range.StartUtc, range.EndUtc);
        ClearAppsPresetChips();
        UpdateAppsHint();
        await RefreshAppsAsync(force: true);
    }

    private void ClearAppsPresetChips()
    {
        _syncingAppsPresetChips = true;
        try
        {
            AppsPresetRecent7Days.IsChecked = false;
            AppsPresetRecent30Days.IsChecked = false;
            AppsPresetRecent90Days.IsChecked = false;
            AppsPresetYesterday.IsChecked = false;
            AppsPresetToday.IsChecked = false;
        }
        finally
        {
            _syncingAppsPresetChips = false;
        }
    }

    private void UpdateAppsHint()
    {
        if (_appsRange is not { } range)
        {
            return;
        }

        var suffix = _appsRangeClamped ? " · 最多 90 天" : string.Empty;
        AppsRangeHintText.Text = $"{FormatRangeShort(range)} · 独立于其他页{suffix}";
    }

    private async Task RefreshAppsAsync(bool force = false)
    {
        if (_appsRefreshRunning || _repository is null)
        {
            return;
        }

        if (!force && DateTimeOffset.UtcNow - _lastAppsUiRefresh < TimeSpan.FromSeconds(5))
        {
            return;
        }

        _appsRefreshRunning = true;
        try
        {
            if (_appsPreset != TimeRangePreset.Custom)
            {
                await SyncAppsRangeFromPresetAsync();
            }

            if (_appsRange is not { } range)
            {
                return;
            }

            if (force && _recorder is not null)
            {
                try
                {
                    await _recorder.FlushNowAsync(_lifetimeCancellation.Token);
                }
                catch (Exception) when (!_isClosing)
                {
                }
            }

            var usages = await _repository.QueryAppUsageAsync(
                range.StartUtc,
                range.EndUtc,
                _lifetimeCancellation.Token);

            var byKey = new Dictionary<string, AppUsage>(StringComparer.Ordinal);
            long unknownMs = 0;
            foreach (var usage in usages)
            {
                if (AppIdentity.IsUnknown(usage.AppName))
                {
                    unknownMs += usage.ForegroundMs;
                    continue;
                }

                byKey[usage.AppName] = usage;
            }

            _appsUsageByKey = byKey;

            var rows = SortAppRows(byKey.Values
                .Select(usage => new AppRow(
                    usage,
                    AppDisplayNames.Resolve(usage.AppName),
                    FormatAppDuration(usage.ForegroundMs),
                    $"活跃 {FormatAppDuration(usage.ActiveMs)}",
                    $"{usage.TotalCount:N0} 次",
                    usage.ActiveShare * 100d)))
                .ToArray();

            var previous = _appsSelectedApp;
            var signature = BuildAppsSignature(byKey, range);
            // 列表每 5 秒重查一次，但只有数字真的变了才重建 ItemsSource：
            // 否则滚动位置会被周期性刷新顶回顶部。
            var listChanged = !string.Equals(signature, _appsRowSignature, StringComparison.Ordinal) ||
                              AppsListBox.ItemsSource is null;
            _appsRowSignature = signature;

            if (listChanged)
            {
                SetAppsListItems(rows, previous);

                AppsEmptyText.Visibility = rows.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
                AppsEmptyText.Text = _settings?.EnableAppTracking == true
                    ? "这个范围里还没有应用数据。开启采集之后的输入才会归到应用上。"
                    : "应用采集当前关闭。到「设置 → 采集与数据」开启后才会产生数据。";
            }

            UpdateAppsTrackingStatus(unknownMs);
            _lastAppsUiRefresh = DateTimeOffset.UtcNow;
            UpdateAppsHint();

            if (AppsListBox.SelectedItem is AppRow selected)
            {
                _appsSelectedApp = selected.Key;
                if (listChanged || force || _appsLastCounts is null)
                {
                    await RefreshAppsDetailAsync();
                }
            }
            else
            {
                _appsSelectedApp = null;
                ShowAppsNoSelection();
            }
        }
        catch (OperationCanceledException) when (_isClosing)
        {
        }
        catch (Exception exception)
        {
            if (!_isClosing)
            {
                AppsRangeHintText.Text = $"查询失败：{exception.Message}";
            }
        }
        finally
        {
            _appsRefreshRunning = false;
        }
    }

    /// <summary>
    /// 切换应用列表的排序口径。已有行直接重排，不重新查库；详情与选中应用保持不变。
    /// </summary>
    private void AppsSortChip_Checked(object sender, RoutedEventArgs eventArgs)
    {
        if (!_uiReady || sender is not RadioButton { Tag: string tag })
        {
            return;
        }

        var byActive = tag == "Active";
        if (_appsSortByActive == byActive)
        {
            return;
        }

        _appsSortByActive = byActive;
        AppsListHintText.Text = byActive ? "按活跃时长排序" : "按前台时长排序";

        if (AppsListBox.ItemsSource is not IEnumerable<AppRow> current)
        {
            return;
        }

        SetAppsListItems(SortAppRows(current).ToArray(), _appsSelectedApp);
    }

    /// <summary>前台口径保持原有顺序；活跃口径先看活跃时长，再以前台时长与输入量打破并列。</summary>
    private IOrderedEnumerable<AppRow> SortAppRows(IEnumerable<AppRow> rows)
    {
        if (_appsSortByActive)
        {
            return rows
                .OrderByDescending(row => row.Usage.ActiveMs)
                .ThenByDescending(row => row.Usage.ForegroundMs)
                .ThenByDescending(row => row.Usage.TotalCount)
                .ThenBy(row => row.Key, StringComparer.Ordinal);
        }

        return rows
            .OrderByDescending(row => row.Usage.ForegroundMs)
            .ThenByDescending(row => row.Usage.TotalCount)
            .ThenBy(row => row.Key, StringComparer.Ordinal);
    }

    /// <summary>替换列表内容并尽量保留原选中项；选中项消失时才落到第一行。</summary>
    private void SetAppsListItems(AppRow[] rows, string? preferredKey)
    {
        _appsSuppressSelection = true;
        try
        {
            AppsListBox.ItemsSource = rows;
            var index = Array.FindIndex(rows, row => row.Key == preferredKey);
            if (index < 0 && rows.Length > 0)
            {
                index = 0;
            }

            AppsListBox.SelectedIndex = index;
        }
        finally
        {
            _appsSuppressSelection = false;
        }
    }

    private async void AppsListBox_SelectionChanged(object sender, SelectionChangedEventArgs eventArgs)
    {
        if (_appsSuppressSelection || !_uiReady)
        {
            return;
        }

        _appsSelectedApp = (AppsListBox.SelectedItem as AppRow)?.Key;
        await RefreshAppsDetailAsync();
    }

    private async Task RefreshAppsDetailAsync()
    {
        if (_repository is null || _appsRange is not { } range || _appsSelectedApp is not { } app)
        {
            ShowAppsNoSelection();
            return;
        }

        try
        {
            var aggregate = await _repository.QueryAppAggregateAsync(
                app,
                range.StartUtc,
                range.EndUtc,
                _lifetimeCancellation.Token);
            // 滚轮距离键承载的是格数不是次数：和总览、分析页一样从这里起就排除。
            var counted = WithoutWheelDistance(aggregate.Counts);
            var total = counted.Aggregate(0UL, (sum, count) => checked(sum + count));

            AppsDetailPanel.Visibility = Visibility.Visible;
            AppsNoSelectionText.Visibility = Visibility.Collapsed;

            if (_appsUsageByKey.TryGetValue(app, out var usage))
            {
                AppsForegroundText.Text = FormatAppDuration(usage.ForegroundMs);
                AppsActiveText.Text = FormatAppDuration(usage.ActiveMs);
                AppsCountText.Text = $"{usage.TotalCount:N0}";
            }
            else
            {
                AppsForegroundText.Text = "—";
                AppsActiveText.Text = "—";
                AppsCountText.Text = total.ToString("N0");
            }

            _appsLastCounts = counted;
            RenderAppsHeatmap();
            AppsHeatmapHintText.Text = $"{AppDisplayNames.Resolve(app)} · {FormatRangeShort(range)}";

            AppsRankingList.ItemsSource = BuildRankingRows(counted, total);
            AppsRankingEmptyText.Visibility = total == 0 ? Visibility.Visible : Visibility.Collapsed;
            AppsCategoryShare.SetData(BuildCategorySlices(counted));

            var timeOfDay = await _repository.QueryAppTimeOfDayAsync(
                app,
                range.StartUtc,
                range.EndUtc,
                _lifetimeCancellation.Token);
            _appsLastTimeOfDay = timeOfDay;
            RenderAppsTimeOfDay();
        }
        catch (OperationCanceledException) when (_isClosing)
        {
        }
        catch (Exception exception)
        {
            if (!_isClosing)
            {
                AppsHeatmapHintText.Text = $"读取失败：{exception.Message}";
            }
        }
    }

    /// <summary>色阶、配色、配列变化时按上一次的数据原样重画，不用等下一次查询。</summary>
    private void RenderAppsHeatmap()
    {
        if (_appsLastCounts is not { } counts)
        {
            return;
        }

        AppsHeatmap.SetData(
            counts,
            NoPressedKeys,
            _currentScaleMode,
            _currentPalette,
            _keyboardBasis,
            _mouseBasis);
    }

    /// <summary>
    /// 应用页的时段分布用逐分钟数据画（1440 个槽位），每块几分钟跟随全局的时段粒度设置。
    /// 只在有数据时重画，避免把空数组塞给控件。
    /// </summary>
    private void RenderAppsTimeOfDay()
    {
        if (_appsLastTimeOfDay is not { } counts)
        {
            return;
        }

        AppsTimeOfDay.SetData(counts, 1, _timelineBucketMinutes, _currentPalette);
    }

    private void ShowAppsNoSelection()
    {
        _appsLastCounts = null;
        _appsLastTimeOfDay = null;
        AppsDetailPanel.Visibility = Visibility.Collapsed;
        AppsNoSelectionText.Visibility = Visibility.Visible;
    }

    /// <summary>
    /// 列表内容的指纹：区间 + 每个应用的三项数字。区间变化一定重建，
    /// 数字没变就不动 ItemsSource——否则每 5 秒一次的刷新会把滚动位置顶回顶部。
    /// </summary>
    private static string BuildAppsSignature(
        IReadOnlyDictionary<string, AppUsage> byKey,
        (long StartUtc, long EndUtc) range)
    {
        var builder = new StringBuilder(64 + (byKey.Count * 32));
        builder.Append(range.StartUtc).Append('-').Append(range.EndUtc).Append('|');
        foreach (var usage in byKey.Values.OrderBy(item => item.AppName, StringComparer.Ordinal))
        {
            builder.Append(usage.AppName).Append(':')
                .Append(usage.TotalCount).Append(':')
                .Append(usage.ForegroundMs).Append(':')
                .Append(usage.ActiveMs).Append(';');
        }

        return builder.ToString();
    }

    private void UpdateAppsTrackingStatus(long unknownMs)
    {
        if (_settings?.EnableAppTracking == true)
        {
            var since = _settings.AppTrackingSinceUtc > 0
                ? DateTimeOffset.FromUnixTimeSeconds(_settings.AppTrackingSinceUtc).ToLocalTime()
                    .ToString("yyyy-MM-dd HH:mm")
                : null;
            AppsTrackingStatusText.Text = since is null
                ? "正在采集前台应用名。"
                : $"正在采集前台应用名，从 {since} 开始；更早的时间没有应用数据。";
        }
        else
        {
            AppsTrackingStatusText.Text = "应用采集当前关闭。开启后只记录前台窗口的进程名。";
        }

        if (unknownMs > 0)
        {
            AppsTrackingStatusText.Text +=
                $"\n另有 {FormatAppDuration(unknownMs)} 无法识别应用（提权窗口或反作弊程序），未计入列表。";
        }
    }

    private async void AppsClearButton_Click(object sender, RoutedEventArgs eventArgs)
    {
        if (_repository is null)
        {
            return;
        }

        var confirmed = await ShowConfirmAsync(
            "清空应用数据",
            "将删除所有按应用归集的记录（前台时长、应用内按键次数）。总览页的全局统计与历史不受影响，此操作不可撤销。",
            "清空");
        if (!confirmed)
        {
            return;
        }

        try
        {
            await _repository.DeleteAppUsageAsync(_lifetimeCancellation.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception exception)
        {
            MessageBox.Show(this, $"清空失败：{exception.Message}", "Keyana",
                MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }

        _appsSelectedApp = null;
        await RefreshAppsAsync(force: true);
    }

    private static string FormatAppDuration(long milliseconds)    {
        var minutes = milliseconds / 60_000;
        if (minutes < 60)
        {
            return $"{minutes} 分";
        }

        var hours = minutes / 60;
        var rest = minutes % 60;
        return rest == 0 ? $"{hours} 小时" : $"{hours} 小时 {rest} 分";
    }

    /// <summary>
    /// 按设置启停前台追踪。关闭时不创建任何 Win32 钩子与定时器：
    /// 「关掉采集」必须是真关，而不是记完再丢。
    /// </summary>
    private void ApplyAppTrackingState()
    {
        var enabled = _settings?.EnableAppTracking == true && _recorder is not null;

        if (enabled)
        {
            if (_appTracker is null)
            {
                var tracker = new ForegroundWindowTracker(
                    (app, startUnixMs, endUnixMs) => _recorder?.AddForegroundTime(app, startUnixMs, endUnixMs),
                    app => _recorder?.SetForegroundApp(app));
                _appTracker = tracker;
                tracker.Start();
            }
        }
        else if (_appTracker is not null)
        {
            _appTracker.Dispose();
            _appTracker = null;
            _recorder?.SetForegroundApp(null);
        }

        UpdateAppsTrackingStatus(unknownMs: 0);
    }

    /// <summary>
    /// 应用名采集开关。打开前先说明采集范围，用户确认后才真正开始；
    /// 取消勾选立刻停止，已有数据保留（应用页里可以单独清空）。
    /// </summary>
    private async void AppTrackingCheckBox_Changed(object sender, RoutedEventArgs eventArgs)
    {
        if (!_uiReady || _settingsUiUpdating || _settings is null)
        {
            return;
        }

        var wanted = AppTrackingCheckBox.IsChecked == true;
        if (wanted == _settings.EnableAppTracking)
        {
            return;
        }

        if (wanted)
        {
            var accepted = await ShowConfirmAsync(
                "开启前台应用采集",
                "Keyana 将记录当前前台窗口所属的进程名（例如 chrome、devenv），用于按应用汇总按键与使用时间。\n\n"
                + "不记录：窗口标题、网页地址、输入内容、后台应用。\n"
                + "数据只保存在本机 Data\\keyana.db，可随时在应用页单独清空。\n\n"
                + "开启之前的输入无法回填，应用数据从开启这一刻开始累积。",
                "开始采集");
            if (!accepted)
            {
                _settingsUiUpdating = true;
                try
                {
                    AppTrackingCheckBox.IsChecked = false;
                }
                finally
                {
                    _settingsUiUpdating = false;
                }

                return;
            }

            _settings.AppTrackingConsentVersion = AppTrackingConsentVersion;
            if (_settings.AppTrackingSinceUtc == 0)
            {
                _settings.AppTrackingSinceUtc = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            }
        }

        _settings.EnableAppTracking = wanted;
        ApplyAppTrackingState();
        _ = SaveSettingsAsync();

        if (AppsPage.Visibility == Visibility.Visible)
        {
            await RefreshAppsAsync(force: true);
        }
    }
}

/// <summary>应用列表的一行。保留原始 <see cref="AppUsage"/>，切换排序时无需重新查询。</summary>
internal sealed record AppRow(
    AppUsage Usage,
    string DisplayName,
    string ForegroundText,
    string ActiveText,
    string CountText,
    double Share)
{
    /// <summary>存储里的原始应用名，显示名只用于展示。</summary>
    public string Key => Usage.AppName;
}
