using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using Keyana.App.Theme;
using Keyana.Core;

namespace Keyana.App.Controls;

/// <summary>时段详情里的拖选结果（单位为「一天中的第几分钟」）。</summary>
public sealed class TimelineSelectionEventArgs(int startMinute, int endMinute) : EventArgs
{
    public int StartMinute { get; } = startMinute;

    public int EndMinute { get; } = endMinute;
}

/// <summary>
/// 时段详情的放大条：画出「一天中的某一段」，左键拖动框选放大，右键单击返回上一层。
///
/// 粒度由宿主决定（默认按视野长度自动挑），这里只负责：把视野内的分钟按粒度聚合成块、
/// 自绘（设备像素对齐，块与块之间不会露缝）、给出悬停提示、拖选时画遮罩。
/// </summary>
public sealed class TimelineZoomStrip : FrameworkElement
{
    private const double LabelHeight = 22;

    private readonly ToolTip _toolTip = new()
    {
        Placement = PlacementMode.Mouse,
        StaysOpen = true,
    };

    private IReadOnlyList<ulong> _counts = new ulong[TimelineZoom.MinuteCount];
    private int _viewStartMinute;
    private int _viewEndMinute = TimelineZoom.MinuteCount;
    private int _bucketMinutes = 10;
    private int? _dragAnchorMinute;
    private int? _dragCurrentMinute;
    private int _hoverBlock = -1;
    private HeatPalette _palette = HeatPalette.BlueMagenta;

    public TimelineZoomStrip()
    {
        SnapsToDevicePixels = true;
        ClipToBounds = true;
        Focusable = false;
        Cursor = Cursors.Cross;
    }

    /// <summary>拖选完成（松手且选区足够宽）。</summary>
    public event EventHandler<TimelineSelectionEventArgs>? SelectionCompleted;

    /// <summary>右键单击：请求返回上一层。</summary>
    public event EventHandler? BackRequested;

    public int ViewStartMinute => _viewStartMinute;

    public int ViewEndMinute => _viewEndMinute;

    public int BucketMinutes => _bucketMinutes;

    /// <summary>配色跟随主卡片：详情只是放大，不该换一套颜色。</summary>
    public HeatPalette Palette
    {
        get => _palette;
        set
        {
            if (_palette == value)
            {
                return;
            }

            _palette = value;
            InvalidateVisual();
        }
    }

    public void SetData(IReadOnlyList<ulong> counts)
    {
        ArgumentNullException.ThrowIfNull(counts);
        if (counts.Count != TimelineZoom.MinuteCount)
        {
            throw new ArgumentException($"时段详情需要 {TimelineZoom.MinuteCount} 个分钟值。", nameof(counts));
        }

        _counts = counts;
        InvalidateVisual();
    }

    public void SetViewport(int startMinute, int endMinute, int bucketMinutes)
    {
        _viewStartMinute = startMinute;
        _viewEndMinute = endMinute;
        _bucketMinutes = Math.Max(1, bucketMinutes);
        CloseToolTip();
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        var width = ActualWidth;
        var height = ActualHeight;
        if (width <= 0 || height <= 0)
        {
            return;
        }

        var barHeight = Math.Max(8, height - LabelHeight);
        var blocks = AggregateBlocks();
        if (blocks.Length == 0)
        {
            return;
        }

        var maximum = 0UL;
        foreach (var value in blocks)
        {
            if (value > maximum)
            {
                maximum = value;
            }
        }

        // 边界对齐到设备像素：非 100% 缩放时相邻块各自反锯齿会在边界上露出背景。
        var dpi = VisualTreeHelper.GetDpi(this);
        var scaleX = dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1d;
        var widthInPixels = width * scaleX;

        var columns = new List<(double Left, double Right, double Intensity, bool HasData)>();
        for (var index = 0; index < blocks.Length; index++)
        {
            var leftPixel = Math.Round(index * widthInPixels / blocks.Length);
            var rightPixel = Math.Round((index + 1) * widthInPixels / blocks.Length);
            var count = blocks[index];
            var intensity = maximum == 0 ? 0d : Math.Sqrt(count / (double)maximum);

            if (rightPixel <= leftPixel)
            {
                if (columns.Count > 0)
                {
                    var last = columns[^1];
                    columns[^1] = (last.Left, last.Right, Math.Max(last.Intensity, intensity),
                        last.HasData || count > 0);
                }

                continue;
            }

            columns.Add((leftPixel / scaleX, rightPixel / scaleX, intensity, count > 0));
        }

        var guidelines = new GuidelineSet();
        foreach (var column in columns)
        {
            guidelines.GuidelinesX.Add(column.Left);
            guidelines.GuidelinesX.Add(column.Right);
        }

        drawingContext.PushGuidelineSet(guidelines);
        try
        {
            var brushes = new Dictionary<Color, SolidColorBrush>();
            foreach (var (left, right, intensity, hasData) in columns)
            {
                var color = hasData
                    ? HeatPaletteColors.GetColor(_palette, 1, intensity)
                    : ControlTheme.ActivityInactive;
                if (!brushes.TryGetValue(color, out var brush))
                {
                    brush = new SolidColorBrush(color);
                    brush.Freeze();
                    brushes[color] = brush;
                }

                drawingContext.DrawRectangle(brush, null, new Rect(left, 0, right - left, barHeight));
            }
        }
        finally
        {
            drawingContext.Pop();
        }

        DrawLabels(drawingContext, width, barHeight, height, dpi.PixelsPerDip);
        DrawSelection(drawingContext, width, barHeight, dpi.PixelsPerDip);
    }

    private ulong[] AggregateBlocks()
    {
        var blocks = new ulong[(_viewEndMinute - _viewStartMinute) / _bucketMinutes];
        for (var index = 0; index < blocks.Length; index++)
        {
            var start = _viewStartMinute + (index * _bucketMinutes);
            var total = 0UL;
            for (var offset = 0; offset < _bucketMinutes; offset++)
            {
                var minute = start + offset;
                if (minute >= _viewEndMinute || minute >= _counts.Count)
                {
                    break;
                }

                total = checked(total + _counts[minute]);
            }

            blocks[index] = total;
        }

        return blocks;
    }

    private void DrawLabels(DrawingContext drawingContext, double width, double barHeight, double height, double pixelsPerDip)
    {
        var brush = new SolidColorBrush(ControlTheme.WeakText);
        brush.Freeze();
        var step = LabelStep();
        var typeface = new Typeface("Segoe UI");

        for (var minute = _viewStartMinute; minute <= _viewEndMinute; minute += step)
        {
            var fraction = (minute - _viewStartMinute) / (double)(_viewEndMinute - _viewStartMinute);
            var x = fraction * width;
            var text = new FormattedText(
                TimeOfDayTimelineControl.FormatMinute(minute),
                CultureInfo.CurrentCulture,
                FlowDirection.LeftToRight,
                typeface,
                10,
                brush,
                pixelsPerDip);

            // 两端的标签往里收，别被画布裁掉一半。
            var left = Math.Clamp(x - (text.Width / 2), 0, Math.Max(0, width - text.Width));
            drawingContext.DrawText(text, new Point(left, barHeight + 4));
        }
    }

    private int LabelStep()
    {
        var span = _viewEndMinute - _viewStartMinute;
        foreach (var step in new[] { 10, 15, 30, 60, 120, 180, 360 })
        {
            if (span / step <= 8)
            {
                return step;
            }
        }

        return 720;
    }

    private void DrawSelection(DrawingContext drawingContext, double width, double barHeight, double pixelsPerDip)
    {
        if (_dragAnchorMinute is not { } anchor || _dragCurrentMinute is not { } current)
        {
            return;
        }

        var span = Math.Max(1, _viewEndMinute - _viewStartMinute);
        var from = Math.Min(anchor, current);
        var to = Math.Max(anchor, current);
        var left = (from - _viewStartMinute) / (double)span * width;
        var right = (to - _viewStartMinute) / (double)span * width;

        var dim = new SolidColorBrush(Color.FromArgb(0x80, 0, 0, 0));
        dim.Freeze();
        if (left > 0)
        {
            drawingContext.DrawRectangle(dim, null, new Rect(0, 0, left, barHeight));
        }

        if (right < width)
        {
            drawingContext.DrawRectangle(dim, null, new Rect(right, 0, width - right, barHeight));
        }

        var accent = new SolidColorBrush(ControlTheme.PressedBorder);
        accent.Freeze();
        var pen = new Pen(accent, 1.5);
        pen.Freeze();
        drawingContext.DrawRectangle(null, pen, new Rect(left, 0, Math.Max(1, right - left), barHeight));

        var label = new FormattedText(
            $"{TimeOfDayTimelineControl.FormatMinute(from)} – {TimeOfDayTimelineControl.FormatMinute(to)}",
            CultureInfo.CurrentCulture,
            FlowDirection.LeftToRight,
            new Typeface("Segoe UI"),
            10,
            accent,
            pixelsPerDip);
        var labelX = Math.Clamp((left + right) / 2 - (label.Width / 2), 0, Math.Max(0, width - label.Width));
        drawingContext.DrawText(label, new Point(labelX, Math.Max(0, barHeight - label.Height - 2)));
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs eventArgs)
    {
        base.OnMouseLeftButtonDown(eventArgs);
        CaptureMouse();
        _dragAnchorMinute = MinuteAt(eventArgs.GetPosition(this).X);
        _dragCurrentMinute = _dragAnchorMinute;
        CloseToolTip();
        InvalidateVisual();
        eventArgs.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs eventArgs)
    {
        base.OnMouseMove(eventArgs);

        if (_dragAnchorMinute is not null)
        {
            _dragCurrentMinute = MinuteAt(eventArgs.GetPosition(this).X);
            InvalidateVisual();
            return;
        }

        var block = BlockAt(eventArgs.GetPosition(this).X);
        if (block == _hoverBlock)
        {
            return;
        }

        _hoverBlock = block;
        if (block < 0 || block >= (_viewEndMinute - _viewStartMinute) / _bucketMinutes)
        {
            CloseToolTip();
            return;
        }

        var start = _viewStartMinute + (block * _bucketMinutes);
        var end = Math.Min(_viewEndMinute, start + _bucketMinutes);
        ulong total = 0;
        for (var minute = start; minute < end; minute++)
        {
            total = checked(total + _counts[minute]);
        }

        _toolTip.Content =
            $"{TimeOfDayTimelineControl.FormatMinute(start)}—{TimeOfDayTimelineControl.FormatMinute(end)}\n输入次数：{total:N0}";
        _toolTip.PlacementTarget = this;
        if (!_toolTip.IsOpen)
        {
            _toolTip.IsOpen = true;
        }
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs eventArgs)
    {
        base.OnMouseLeftButtonUp(eventArgs);

        var anchor = _dragAnchorMinute;
        var current = _dragCurrentMinute;
        _dragAnchorMinute = null;
        _dragCurrentMinute = null;
        InvalidateVisual();
        ReleaseMouseCapture();

        if (anchor is not { } from || current is not { } to)
        {
            return;
        }

        var start = Math.Min(from, to);
        var end = Math.Max(from, to);
        // 至少框进两个块，否则一次手抖的点击就会把视野缩到一格。
        if (end - start < _bucketMinutes * 2)
        {
            return;
        }

        SelectionCompleted?.Invoke(this, new TimelineSelectionEventArgs(start, end));
        eventArgs.Handled = true;
    }

    protected override void OnMouseRightButtonUp(MouseButtonEventArgs eventArgs)
    {
        base.OnMouseRightButtonUp(eventArgs);
        BackRequested?.Invoke(this, EventArgs.Empty);
        eventArgs.Handled = true;
    }

    protected override void OnMouseLeave(MouseEventArgs eventArgs)
    {
        base.OnMouseLeave(eventArgs);
        _hoverBlock = -1;
        CloseToolTip();
    }

    private void CloseToolTip()
    {
        _hoverBlock = -1;
        _toolTip.IsOpen = false;
    }

    /// <summary>像素位置换算成「一天中的第几分钟」，吸附到当前粒度。</summary>
    private int MinuteAt(double x)
    {
        var span = _viewEndMinute - _viewStartMinute;
        if (ActualWidth <= 0 || span <= 0)
        {
            return _viewStartMinute;
        }

        var fraction = Math.Clamp(x / ActualWidth, 0, 1);
        var minute = _viewStartMinute + (int)Math.Round(fraction * span);
        return Math.Clamp(minute / _bucketMinutes * _bucketMinutes, 0, TimelineZoom.MinuteCount);
    }

    private int BlockAt(double x)
    {
        var span = _viewEndMinute - _viewStartMinute;
        var blocks = span / _bucketMinutes;
        if (ActualWidth <= 0 || blocks <= 0)
        {
            return -1;
        }

        return (int)(Math.Clamp(x / ActualWidth, 0, 0.9999) * blocks);
    }
}
