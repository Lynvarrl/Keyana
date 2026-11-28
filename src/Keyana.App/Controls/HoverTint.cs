using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace Keyana.App.Controls;

/// <summary>
/// 悬停/按下的「泛白层」：一块铺满宿主控件、不吃鼠标事件的覆盖层，靠动画改自己的不透明度。
///
/// 为什么不用 Trigger 直接换背景色：换色是硬切，视觉上像被闪了一下。这里把状态变化做成
/// 140ms 的渐变，按下时更快（60ms），松开回到悬停的浓度，移开再慢慢淡掉——和系统里
/// 侧边栏那种「啪」地变白完全不同。颜色本身由 Background 传入（深色主题给白色、
/// 浅色给黑色），所以同一套行为在两个主题下都成立。
/// </summary>
public sealed class HoverTint : Border
{
    private static readonly TimeSpan EnterDuration = TimeSpan.FromMilliseconds(140);
    private static readonly TimeSpan PressDuration = TimeSpan.FromMilliseconds(60);
    private static readonly TimeSpan ReleaseDuration = TimeSpan.FromMilliseconds(90);
    private static readonly TimeSpan LeaveDuration = TimeSpan.FromMilliseconds(200);

    public static readonly DependencyProperty HoverOpacityProperty = DependencyProperty.Register(
        nameof(HoverOpacity), typeof(double), typeof(HoverTint), new PropertyMetadata(0.05));

    public static readonly DependencyProperty PressOpacityProperty = DependencyProperty.Register(
        nameof(PressOpacity), typeof(double), typeof(HoverTint), new PropertyMetadata(0.10));

    public static readonly DependencyProperty HostProperty = DependencyProperty.Register(
        nameof(Host), typeof(FrameworkElement), typeof(HoverTint), new PropertyMetadata(null, OnHostChanged));

    private FrameworkElement? _attached;

    public HoverTint()
    {
        IsHitTestVisible = false;
        SnapsToDevicePixels = true;
        Opacity = 0;
        Loaded += (_, _) => Attach(resolveFromTree: true);
        Unloaded += (_, _) => Detach();
    }

    /// <summary>悬停时的浓度。</summary>
    public double HoverOpacity
    {
        get => (double)GetValue(HoverOpacityProperty);
        set => SetValue(HoverOpacityProperty, value);
    }

    /// <summary>按下时的浓度（要比悬停更明显）。</summary>
    public double PressOpacity
    {
        get => (double)GetValue(PressOpacityProperty);
        set => SetValue(PressOpacityProperty, value);
    }

    /// <summary>宿主控件。模板里留空时会取 TemplatedParent，普通布局里用 Binding 指过去。</summary>
    public FrameworkElement? Host
    {
        get => (FrameworkElement?)GetValue(HostProperty);
        set => SetValue(HostProperty, value);
    }

    private static void OnHostChanged(DependencyObject sender, DependencyPropertyChangedEventArgs eventArgs)
    {
        if (sender is HoverTint tint && tint.IsLoaded)
        {
            tint.Attach(resolveFromTree: false);
        }
    }

    private void Attach(bool resolveFromTree)
    {
        if (resolveFromTree)
        {
            var host = Host ?? TemplatedParent as FrameworkElement ?? Parent as FrameworkElement;
            if (host is null || ReferenceEquals(host, _attached))
            {
                return;
            }

            Detach();
            _attached = host;
            host.MouseEnter += OnHostMouseEnter;
            host.MouseLeave += OnHostMouseLeave;
            host.PreviewMouseLeftButtonDown += OnHostMouseDown;
            host.PreviewMouseLeftButtonUp += OnHostMouseUp;
            host.IsEnabledChanged += OnHostIsEnabledChanged;
            return;
        }

        Detach();
        Attach(resolveFromTree: true);
    }

    private void Detach()
    {
        if (_attached is not { } host)
        {
            return;
        }

        host.MouseEnter -= OnHostMouseEnter;
        host.MouseLeave -= OnHostMouseLeave;
        host.PreviewMouseLeftButtonDown -= OnHostMouseDown;
        host.PreviewMouseLeftButtonUp -= OnHostMouseUp;
        host.IsEnabledChanged -= OnHostIsEnabledChanged;
        _attached = null;
    }

    private void OnHostMouseEnter(object sender, MouseEventArgs eventArgs)
    {
        if (_attached?.IsEnabled != false)
        {
            AnimateTo(HoverOpacity, EnterDuration);
        }
    }

    private void OnHostMouseLeave(object sender, MouseEventArgs eventArgs) => AnimateTo(0, LeaveDuration);

    private void OnHostMouseDown(object sender, MouseButtonEventArgs eventArgs)
    {
        if (_attached?.IsEnabled != false)
        {
            AnimateTo(PressOpacity, PressDuration);
        }
    }

    private void OnHostMouseUp(object sender, MouseButtonEventArgs eventArgs) =>
        // 松开时还在按钮上就退回「悬停」的浓度，已经移出去了就淡掉，而不是直接归零再闪一下。
        AnimateTo(_attached?.IsMouseOver == true ? HoverOpacity : 0, ReleaseDuration);

    private void OnHostIsEnabledChanged(object sender, DependencyPropertyChangedEventArgs eventArgs)
    {
        if (_attached?.IsEnabled == false)
        {
            AnimateTo(0, LeaveDuration);
        }
    }

    private void AnimateTo(double target, TimeSpan duration)
    {
        var animation = new DoubleAnimation(Opacity, target, duration)
        {
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut },
            FillBehavior = FillBehavior.HoldEnd,
        };

        BeginAnimation(OpacityProperty, animation, HandoffBehavior.SnapshotAndReplace);
    }
}
