using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Keyana.App.Controls;
using Keyana.Core;
using Keyana.Storage;

namespace Keyana.App;

/// <summary>
/// 时段详情浮层（放大镜）。
///
/// 只负责「看哪一段、看多细」：不改统计范围，不动上面的任何指标。
/// 视野是一个栈——每拖选一次压一层，右键单击退一层，退到全天再退就关闭。
/// </summary>
public partial class MainWindow
{
    private readonly List<(int Start, int End)> _detailStack = [];
    private int _detailBucket = TimeOfDayTimelineControl.DefaultBucketMinutes;
    private bool _detailUpdating;

    private bool IsTimelineDetailOpen => TimelineDetailOverlay.Visibility == Visibility.Visible;

    private void InitializeTimelineDetail()
    {
        TimelineDetailStrip.SelectionCompleted +=
            (_, eventArgs) => PushTimelineViewport(eventArgs.StartMinute, eventArgs.EndMinute);
        TimelineDetailStrip.BackRequested += (_, _) => GoBackTimelineDetail();
        TimelineDetailBucketPicker.ValueChanged += (_, _) => OnDetailBucketChanged();
        DailyTimeline.MinuteDoubleClicked += OnTimelineMinuteDoubleClicked;
    }

    /// <summary>双击时段条：以双击处所在的小时作为初始视野（60 块铺满，立刻可读）。</summary>
    private async void OnTimelineMinuteDoubleClicked(object? sender, int minuteOfDay) =>
        await OpenTimelineDetailAsync(minuteOfDay);

    private async Task OpenTimelineDetailAsync(int minuteOfDay)
    {
        if (_selectedRange is null)
        {
            return;
        }

        var hourStart = Math.Clamp(minuteOfDay / 60 * 60, 0, TimelineZoom.MinuteCount - 60);
        _detailStack.Clear();
        _detailStack.Add((0, TimelineZoom.MinuteCount));
        _detailStack.Add((hourStart, hourStart + 60));
        _detailBucket = TimelineZoom.BucketFor(60);

        TimelineDetailOverlay.Visibility = Visibility.Visible;
        TimelineDetailOverlay.Focus();
        Keyboard.Focus(TimelineDetailOverlay);
        UpdateTimelineDetail();

        await EnsureTimelineMinutesAsync(force: true);
        UpdateTimelineDetail();
    }

    private void TimelineDetailCloseButton_Click(object sender, RoutedEventArgs eventArgs) => CloseTimelineDetail();

    private void CloseTimelineDetail()
    {
        TimelineDetailOverlay.Visibility = Visibility.Collapsed;
        _detailStack.Clear();
    }

    private void TimelineDetailOverlay_PreviewKeyDown(object sender, KeyEventArgs eventArgs)
    {
        if (!IsTimelineDetailOpen || _detailStack.Count == 0)
        {
            return;
        }

        var (start, end) = _detailStack[^1];
        var span = end - start;
        switch (eventArgs.Key)
        {
            case Key.Escape:
                CloseTimelineDetail();
                break;
            case Key.Back:
                GoBackTimelineDetail();
                break;
            case Key.Left:
                MoveTimelineViewport(TimelineZoom.Pan(start, end, -(span / 4)));
                break;
            case Key.Right:
                MoveTimelineViewport(TimelineZoom.Pan(start, end, span / 4));
                break;
            case Key.OemPlus or Key.Add:
                MoveTimelineViewport(TimelineZoom.Scale(start, end, 0.6, _detailBucket));
                break;
            case Key.OemMinus or Key.Subtract:
                MoveTimelineViewport(TimelineZoom.Scale(start, end, 1.6, _detailBucket));
                break;
            default:
                return;
        }

        eventArgs.Handled = true;
    }

    /// <summary>拖选放大：压一层新视野。比当前视野还宽或太窄的拖选直接忽略。</summary>
    private void PushTimelineViewport(int startMinute, int endMinute)
    {
        if (_detailStack.Count == 0)
        {
            return;
        }

        var current = _detailStack[^1];
        var bucket = TimelineZoom.BucketFor(endMinute - startMinute);
        var (start, end) = TimelineZoom.Normalize(startMinute, endMinute, bucket);
        if (end - start >= current.End - current.Start)
        {
            return;
        }

        _detailBucket = bucket;
        _detailStack.Add((start, end));
        UpdateTimelineDetail();
    }

    private void MoveTimelineViewport((int Start, int End) viewport)
    {
        if (_detailStack.Count == 0)
        {
            return;
        }

        _detailBucket = Math.Min(_detailBucket, TimelineZoom.BucketFor(viewport.End - viewport.Start));
        _detailStack[^1] = viewport;
        UpdateTimelineDetail();
    }

    private void GoBackTimelineDetail()
    {
        if (_detailStack.Count > 1)
        {
            _detailStack.RemoveAt(_detailStack.Count - 1);
            UpdateTimelineDetail();
            return;
        }

        CloseTimelineDetail();
    }

    private void PopToDepth(int depth)
    {
        if (depth < 0 || depth >= _detailStack.Count - 1)
        {
            return;
        }

        _detailStack.RemoveRange(depth + 1, _detailStack.Count - depth - 1);
        UpdateTimelineDetail();
    }

    private void OnDetailBucketChanged()
    {
        if (_detailUpdating)
        {
            return;
        }

        _detailBucket = TimelineDetailBucketPicker.Value;
        UpdateTimelineDetail();
    }

    /// <summary>重画浮层：视野、粒度、副标题、面包屑。</summary>
    private void UpdateTimelineDetail()
    {
        if (!IsTimelineDetailOpen || _detailStack.Count == 0)
        {
            return;
        }

        _detailUpdating = true;
        try
        {
            var (start, end) = _detailStack[^1];
            TimelineDetailBucketPicker.Value = _detailBucket;
            TimelineDetailStrip.Palette = _currentPalette;
            TimelineDetailStrip.SetViewport(start, end, _detailBucket);
            TimelineDetailStrip.SetData(BuildDetailMinuteData());
            TimelineDetailSubtitle.Text = DescribeTimelineDetail(start, end);
        }
        finally
        {
            _detailUpdating = false;
        }

        RebuildDetailBreadcrumb();
    }

    /// <summary>只有数据变了（实时刷新）时走这条：不动面包屑，不重建控件。</summary>
    private void RefreshTimelineDetailData()
    {
        if (!IsTimelineDetailOpen)
        {
            return;
        }

        TimelineDetailStrip.Palette = _currentPalette;
        TimelineDetailStrip.SetData(BuildDetailMinuteData());
    }

    private IReadOnlyList<ulong> BuildDetailMinuteData()
    {
        if (_timelineMinuteTotals is not { } stored)
        {
            return new ulong[TimelineZoom.MinuteCount];
        }

        var minutes = (ulong[])stored.Clone();
        AddLiveMinuteToTimeline(minutes);
        return minutes;
    }

    private string DescribeTimelineDetail(int start, int end)
    {
        var sameDay = _selectedRange is { } range && range.EndUtc - range.StartUtc <= SecondsPerDay;
        var scope = sameDay ? "所选范围按每天相同的时段汇总" : "所选范围按每天相同的时段累加（多日叠加）";
        var blocks = Math.Max(1, (end - start) / _detailBucket);
        var state = _timelineMinuteTotals is null ? " · 分钟数据加载中…" : string.Empty;
        return $"{scope} · {TimeOfDayTimelineControl.FormatMinute(start)}–{TimeOfDayTimelineControl.FormatMinute(end)}" +
               $" · 每块 {_detailBucket} 分钟（{blocks} 块）{state}";
    }

    private void RebuildDetailBreadcrumb()
    {
        TimelineDetailBreadcrumb.Children.Clear();
        for (var index = 0; index < _detailStack.Count; index++)
        {
            var level = _detailStack[index];
            var isCurrent = index == _detailStack.Count - 1;
            var text = level.Start == 0 && level.End == TimelineZoom.MinuteCount
                ? "全天"
                : $"{TimeOfDayTimelineControl.FormatMinute(level.Start)}–{TimeOfDayTimelineControl.FormatMinute(level.End)}";

            if (index > 0)
            {
                var separator = new TextBlock
                {
                    Text = "›",
                    Margin = new Thickness(2, 0, 6, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                };
                separator.SetResourceReference(TextBlock.FontSizeProperty, "FontSizeCaption");
                separator.SetResourceReference(TextBlock.ForegroundProperty, "TertiaryTextBrush");
                TimelineDetailBreadcrumb.Children.Add(separator);
            }

            var depth = index;
            var button = new Button
            {
                Content = text,
                Padding = new Thickness(8, 3, 8, 3),
                Margin = new Thickness(0),
                Focusable = false,
                FontSize = (double)FindResource("FontSizeCaption"),
                IsEnabled = !isCurrent,
                FontWeight = isCurrent ? FontWeights.SemiBold : FontWeights.Normal,
            };
            button.SetResourceReference(StyleProperty, "GhostButtonStyle");
            button.Click += (_, _) => PopToDepth(depth);
            TimelineDetailBreadcrumb.Children.Add(button);
        }
    }
}
