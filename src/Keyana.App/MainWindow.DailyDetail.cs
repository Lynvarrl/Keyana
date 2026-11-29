using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Keyana.App.Controls;

namespace Keyana.App;

/// <summary>
/// 每日活跃详情浮层：纯镜像放大。
///
/// 与时段详情的「放大镜」不同，这里没有视野栈、没有粒度、没有缩放——
/// 只是把卡片当前画的那份数据（范围、配色、主统计范围高亮、悬停提示）放大到整窗看。
/// 概览页「每日活跃」与分析页「每日输入」共用这一个浮层，各自镜像各自的卡片。
/// </summary>
public partial class MainWindow
{
    private DailyActivityControl? _dailyDetailSource;
    private TextBlock? _dailyDetailSubtitleSource;
    private bool _dailyDetailClosing;

    private bool IsDailyDetailOpen => DailyDetailOverlay.Visibility == Visibility.Visible;

    private void InitializeDailyDetail()
    {
        // 浮层打开时窗口被放大：图的高度跟着窗口走，而不是钉死一个数。
        SizeChanged += (_, _) =>
        {
            if (IsDailyDetailOpen)
            {
                UpdateDailyDetailStripHeight();
            }
        };
    }

    /// <summary>双击每日活跃卡片（任意位置，除日期选择器、预设胶囊这些交互控件）。</summary>
    private void DailyCard_MouseLeftButtonDown(object sender, MouseButtonEventArgs eventArgs)
    {
        if (eventArgs.ClickCount != 2 || IsDailyDetailOpen || sender is not DependencyObject root)
        {
            return;
        }

        if (IsInteractiveAncestor(eventArgs.OriginalSource as DependencyObject, root))
        {
            return;
        }

        if (ReferenceEquals(sender, ActivityCard))
        {
            OpenDailyDetail(ActivityStrip, "每日活跃 · 详情", ActivitySummaryText);
        }
        else if (ReferenceEquals(sender, AnalysisDailyCard))
        {
            OpenDailyDetail(AnalysisDailyStrip, "每日输入 · 详情", AnalysisRangeHintText);
        }
    }

    private void OpenDailyDetail(DailyActivityControl source, string title, TextBlock subtitleSource)
    {
        _dailyDetailSource = source;
        _dailyDetailSubtitleSource = subtitleSource;
        _dailyDetailClosing = false;

        DailyDetailTitleText.Text = title;
        DailyDetailOverlay.Visibility = Visibility.Visible;
        SyncDailyDetail();
        UpdateDailyDetailStripHeight();
        AnimateDailyDetailOpen();
        DailyDetailOverlay.Focus();
        Keyboard.Focus(DailyDetailOverlay);
    }

    /// <summary>
    /// 把源卡片当前的数据照搬进浮层。打开时调一次；源卡片刷新（跨天、换范围、
    /// 主统计范围高亮变化）后再调，保证放大视图不会停在打开那一刻的旧数据上。
    /// </summary>
    internal void SyncDailyDetail()
    {
        if (!IsDailyDetailOpen || _dailyDetailSource is not { } source)
        {
            return;
        }

        DailyDetailSubtitleText.Text = _dailyDetailSubtitleSource?.Text ?? string.Empty;
        DailyDetailStrip.SetPalette(source.Palette);
        DailyDetailStrip.SetData(source.Days, source.HighlightStart, source.HighlightEnd);
    }

    /// <summary>图高随窗口变化：小窗口别撑出画面，大窗口给足高度，一小时能分到二十多像素。</summary>
    private void UpdateDailyDetailStripHeight()
    {
        // 用根内容的高度而不是窗口高度：窗口还没显示时 ActualHeight 是 0，离屏渲染也量不准。
        var height = (Content as FrameworkElement)?.ActualHeight ?? ActualHeight;
        DailyDetailStrip.Height = Math.Clamp(height * 0.62, 220, 720);
    }

    /// <summary>入场：轻微放大 + 淡入，与时段详情同一套手感。</summary>
    private void AnimateDailyDetailOpen()
    {
        var duration = TimeSpan.FromMilliseconds(170);
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };

        ResetDailyDetailVisuals();
        DailyDetailCard.Opacity = 0;
        DailyDetailScale.ScaleX = 0.94;
        DailyDetailScale.ScaleY = 0.94;

        DailyDetailCard.BeginAnimation(
            OpacityProperty, new DoubleAnimation(0, 1, duration) { EasingFunction = ease });
        DailyDetailScale.BeginAnimation(
            ScaleTransform.ScaleXProperty, new DoubleAnimation(0.94, 1, duration) { EasingFunction = ease });
        DailyDetailScale.BeginAnimation(
            ScaleTransform.ScaleYProperty, new DoubleAnimation(0.94, 1, duration) { EasingFunction = ease });
    }

    private void DailyDetailCloseButton_Click(object sender, RoutedEventArgs eventArgs) => CloseDailyDetail();

    /// <summary>没有视野栈，右键在浮层任何位置都等于关闭。</summary>
    private void DailyDetailOverlay_PreviewMouseRightButtonUp(object sender, MouseButtonEventArgs eventArgs)
    {
        if (!IsDailyDetailOpen)
        {
            return;
        }

        CloseDailyDetail();
        eventArgs.Handled = true;
    }

    /// <summary>点卡片外的遮罩也关闭；点在卡片内部（含图与文字）不算。</summary>
    private void DailyDetailOverlay_MouseLeftButtonUp(object sender, MouseButtonEventArgs eventArgs)
    {
        if (!IsDailyDetailOpen || _dailyDetailClosing)
        {
            return;
        }

        var source = eventArgs.OriginalSource as DependencyObject;
        while (source is not null)
        {
            if (ReferenceEquals(source, DailyDetailCard))
            {
                return;
            }

            // OriginalSource 可能是 Run 之类的 ContentElement，不能走 VisualTreeHelper。
            source = source is Visual
                ? VisualTreeHelper.GetParent(source)
                : LogicalTreeHelper.GetParent(source);
        }

        CloseDailyDetail();
    }

    private void DailyDetailOverlay_PreviewKeyDown(object sender, KeyEventArgs eventArgs)
    {
        if (!IsDailyDetailOpen || eventArgs.Key != Key.Escape)
        {
            return;
        }

        CloseDailyDetail();
        eventArgs.Handled = true;
    }

    /// <summary>收起：130ms 淡出 + 略缩，与时段详情一致。</summary>
    private void CloseDailyDetail()
    {
        if (!IsDailyDetailOpen || _dailyDetailClosing)
        {
            return;
        }

        _dailyDetailClosing = true;

        var duration = TimeSpan.FromMilliseconds(130);
        var ease = new CubicEase { EasingMode = EasingMode.EaseIn };
        var fade = new DoubleAnimation(DailyDetailCard.Opacity, 0, duration) { EasingFunction = ease };
        fade.Completed += (_, _) => FinishDailyDetailClose();

        DailyDetailCard.BeginAnimation(OpacityProperty, fade);
        DailyDetailScale.BeginAnimation(
            ScaleTransform.ScaleXProperty, new DoubleAnimation(1, 0.97, duration) { EasingFunction = ease });
        DailyDetailScale.BeginAnimation(
            ScaleTransform.ScaleYProperty, new DoubleAnimation(1, 0.97, duration) { EasingFunction = ease });
    }

    private void FinishDailyDetailClose()
    {
        DailyDetailOverlay.Visibility = Visibility.Collapsed;
        _dailyDetailClosing = false;
        _dailyDetailSource = null;
        _dailyDetailSubtitleSource = null;
        ResetDailyDetailVisuals();
    }

    /// <summary>把动画残留清干净，否则下次淡入会从上次的中间值开始。</summary>
    private void ResetDailyDetailVisuals()
    {
        DailyDetailCard.BeginAnimation(OpacityProperty, null);
        DailyDetailScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        DailyDetailScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        DailyDetailCard.Opacity = 1;
        DailyDetailScale.ScaleX = 1;
        DailyDetailScale.ScaleY = 1;
    }
}