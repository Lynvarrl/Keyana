using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Animation;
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
    private bool _detailClosing;

    private bool IsTimelineDetailOpen => TimelineDetailOverlay.Visibility == Visibility.Visible;

    private void InitializeTimelineDetail()
    {
        TimelineDetailStrip.SelectionCompleted +=
            (_, eventArgs) => PushTimelineViewport(eventArgs.StartMinute, eventArgs.EndMinute);
        TimelineDetailBucketPicker.ValueChanged += (_, _) => OnDetailBucketChanged();
        // 浮层打开时窗口被放大：条带高度跟着窗口走，而不是钉死 150。
        SizeChanged += (_, _) =>
        {
            if (IsTimelineDetailOpen)
            {
                UpdateDetailStripHeight();
            }
        };
    }

    /// <summary>
    /// 双击时段卡片（任意位置，除控件本身）：进入详情，视野是**整天**。
    /// 想细看再拖选放大——从全天起步比「猜你想看哪一小时」更不容易错。
    /// </summary>
    private async void TimelineCard_MouseLeftButtonDown(object sender, MouseButtonEventArgs eventArgs)
    {
        if (eventArgs.ClickCount != 2 || IsTimelineDetailOpen || _selectedRange is null)
        {
            return;
        }

        // 双击「每块」滚轮或关闭按钮时不该进详情：那些控件自己处理点击。
        if (IsInteractiveAncestor(eventArgs.OriginalSource as DependencyObject, TimelineCard))
        {
            return;
        }

        await OpenTimelineDetailAsync();
    }

    /// <summary>双击源到卡片根之间是否隔着会自己处理点击的控件（按钮、下拉、输入框）。</summary>
    private static bool IsInteractiveAncestor(DependencyObject? source, DependencyObject root)
    {
        while (source is not null && !ReferenceEquals(source, root))
        {
            if (source is System.Windows.Controls.Primitives.ButtonBase or ComboBox or TextBox)
            {
                return true;
            }

            // OriginalSource 可能是 Run 之类的 ContentElement，不能走 VisualTreeHelper。
            source = source is Visual
                ? VisualTreeHelper.GetParent(source)
                : LogicalTreeHelper.GetParent(source);
        }

        return false;
    }

    private async Task OpenTimelineDetailAsync()
    {
        if (_selectedRange is null || IsTimelineDetailOpen)
        {
            return;
        }

        _detailStack.Clear();
        _detailStack.Add((0, TimelineZoom.MinuteCount));
        // 起始粒度取「卡片当前粒度」和「整天可读粒度」里更细的那个，
        // 这样从 1 分钟粒度点进来不会被突然拉粗。
        _detailBucket = Math.Min(_timelineBucketMinutes, TimelineZoom.BucketFor(TimelineZoom.MinuteCount));

        _detailClosing = false;
        TimelineDetailOverlay.Visibility = Visibility.Visible;
        UpdateDetailStripHeight();
        AnimateTimelineDetailOpen();
        TimelineDetailOverlay.Focus();
        Keyboard.Focus(TimelineDetailOverlay);
        UpdateTimelineDetail();

        await EnsureTimelineMinutesAsync(force: true);
        UpdateTimelineDetail();
    }

    /// <summary>
    /// 条带高度随窗口变化：小窗口别挤占其它内容，大窗口（如 2560×1440）给足高度，
    /// 一眼能看出峰谷的陡缓。上限 520 是实测比较舒服的高度。
    /// </summary>
    private void UpdateDetailStripHeight()
    {
        // 用根内容的高度而不是窗口高度：窗口还没显示时 ActualHeight 是 0，离屏渲染也量不准。
        var height = (Content as FrameworkElement)?.ActualHeight ?? ActualHeight;
        TimelineDetailStrip.Height = Math.Clamp(height * 0.25, 150, 320);
    }

    /// <summary>入场：轻微放大 + 淡入，避免浮层「啪」地一下出现。</summary>
    private void AnimateTimelineDetailOpen()
    {
        var duration = TimeSpan.FromMilliseconds(170);
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };

        // 上一次收起如果被打断，先把残留动画清掉再从头放。
        ResetDetailVisuals();
        TimelineDetailCard.Opacity = 0;
        TimelineDetailScale.ScaleX = 0.94;
        TimelineDetailScale.ScaleY = 0.94;

        TimelineDetailCard.BeginAnimation(
            OpacityProperty, new DoubleAnimation(0, 1, duration) { EasingFunction = ease });
        TimelineDetailScale.BeginAnimation(
            ScaleTransform.ScaleXProperty, new DoubleAnimation(0.94, 1, duration) { EasingFunction = ease });
        TimelineDetailScale.BeginAnimation(
            ScaleTransform.ScaleYProperty, new DoubleAnimation(0.94, 1, duration) { EasingFunction = ease });
    }

    /// <summary>右键在浮层的任何位置（含空白与遮罩）都算「返回上一层」。</summary>
    private void TimelineDetailOverlay_PreviewMouseRightButtonUp(object sender, MouseButtonEventArgs eventArgs)
    {
        if (!IsTimelineDetailOpen)
        {
            return;
        }

        GoBackTimelineDetail();
        eventArgs.Handled = true;
    }

    private void TimelineDetailCloseButton_Click(object sender, RoutedEventArgs eventArgs) => CloseTimelineDetail();

    /// <summary>收起：130ms 淡出 + 略缩，比入场快一点，收得干脆。</summary>
    private void CloseTimelineDetail()
    {
        if (!IsTimelineDetailOpen || _detailClosing)
        {
            return;
        }

        _detailStack.Clear();
        _detailClosing = true;

        var duration = TimeSpan.FromMilliseconds(130);
        var ease = new CubicEase { EasingMode = EasingMode.EaseIn };
        var fade = new DoubleAnimation(TimelineDetailCard.Opacity, 0, duration) { EasingFunction = ease };
        fade.Completed += (_, _) => FinishTimelineDetailClose();

        TimelineDetailCard.BeginAnimation(OpacityProperty, fade);
        TimelineDetailScale.BeginAnimation(
            ScaleTransform.ScaleXProperty, new DoubleAnimation(1, 0.97, duration) { EasingFunction = ease });
        TimelineDetailScale.BeginAnimation(
            ScaleTransform.ScaleYProperty, new DoubleAnimation(1, 0.97, duration) { EasingFunction = ease });
    }

    /// <summary>收起动画结束（或需要立刻收起时）的落地动作。</summary>
    private void FinishTimelineDetailClose()
    {
        TimelineDetailOverlay.Visibility = Visibility.Collapsed;
        _detailClosing = false;
        ResetDetailVisuals();
    }

    /// <summary>把动画残留清干净，否则下次淡入会从上次的中间值开始。</summary>
    private void ResetDetailVisuals()
    {
        TimelineDetailCard.BeginAnimation(OpacityProperty, null);
        TimelineDetailScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        TimelineDetailScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        TimelineDetailCard.Opacity = 1;
        TimelineDetailScale.ScaleX = 1;
        TimelineDetailScale.ScaleY = 1;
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
