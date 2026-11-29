using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Keyana.Core;
using Microsoft.Win32;

namespace Keyana.App.Apps;

/// <summary>
/// 追踪"当前哪个应用在前台"，并把它切成一段段连续区间交给录制器。
///
/// <para>
/// 两条输入通道合并使用，对用户不暴露成选项：
/// <list type="bullet">
/// <item><c>SetWinEventHook(EVENT_SYSTEM_FOREGROUND)</c>：切换瞬间就响应，时间点准；</item>
/// <item>每秒一次轮询 <c>GetForegroundWindow</c>：兜底。UIPI 下提权窗口的事件可能收不到，
/// 只靠钩子会让"当前应用"永久卡在旧值上，之后所有按键都记错应用。</item>
/// </list>
/// </para>
///
/// <para>
/// 时间记账用"区间"而不是"每秒加 1000 毫秒"：每次切换/心跳把
/// <c>[上次切分点, now)</c> 整段交给录制器，由录制器按分钟切开。这样即使
/// 定时器被阻塞几秒，累加出来的毫秒数也不会偏。
/// </para>
///
/// <para>
/// 三个边界都会把区间强制断开，避免把"人不在"记成"在用"：
/// 30 分钟无输入（<see cref="IdleCutoffMs"/>）、锁屏（Win+L）、系统睡眠。
/// </para>
/// </summary>
public sealed class ForegroundWindowTracker : IDisposable
{
    /// <summary>连续无输入超过 30 分钟就停止计时；下一次输入重新开始。</summary>
    public const int IdleCutoffMs = 30 * 60 * 1000;

    /// <summary>心跳间隔。只影响 durability（崩溃最多丢 1 秒），不影响精度。</summary>
    private static readonly TimeSpan SampleInterval = TimeSpan.FromSeconds(1);

    /// <summary>两次心跳间隔超过这个值就认为机器睡过/卡过，中间那段不计时。</summary>
    private const long MaxTickGapMs = 5000;

    private const uint EventSystemForeground = 0x0003;
    private const uint WineventOutOfContext = 0x0000;

    private readonly Action<string?, long, long> _onSpan;
    private readonly Action<string?> _onAppChanged;
    private readonly object _gate = new();
    private readonly WinEventDelegate _winEventCallback;
    private Timer? _timer;
    private IntPtr _hook;
    private string? _currentApp;
    private long _segmentStartMs;
    private long _lastTickMs;
    private bool _active;
    private bool _suspended;
    private IntPtr _lastForegroundWindow;
    private bool _disposed;

    /// <param name="onSpan">一段「该应用在前台」的区间：应用名、起、止（UTC 毫秒）。</param>
    /// <param name="onAppChanged">当前应用变化（含变成 null）。按键归属用它。</param>
    public ForegroundWindowTracker(
        Action<string?, long, long> onSpan,
        Action<string?> onAppChanged)
    {
        _onSpan = onSpan ?? throw new ArgumentNullException(nameof(onSpan));
        _onAppChanged = onAppChanged ?? throw new ArgumentNullException(nameof(onAppChanged));
        _winEventCallback = OnWinEvent;
    }

    /// <summary>
    /// 开始追踪。必须在有消息循环的线程上调用（主窗口的 UI 线程）：
    /// <c>WINEVENT_OUTOFCONTEXT</c> 的回调靠安装线程的消息队列派发。
    /// </summary>
    public void Start()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        lock (_gate)
        {
            if (_timer is not null)
            {
                return;
            }

            var now = NowMs();
            _lastTickMs = now;
            _segmentStartMs = now;
            _active = true;
            _lastForegroundWindow = IntPtr.Zero;
            _currentApp = null;

            _hook = SetWinEventHook(
                EventSystemForeground,
                EventSystemForeground,
                IntPtr.Zero,
                _winEventCallback,
                0,
                0,
                WineventOutOfContext);

            // 钩子装不上不算致命：每秒轮询仍然能工作，只是切换时间点粗一点。
            _timer = new Timer(_ => OnTick(), null, SampleInterval, SampleInterval);
        }

        SystemEvents.SessionSwitch += OnSessionSwitch;
        SystemEvents.PowerModeChanged += OnPowerModeChanged;

        // 立刻取一次当前前台，避免第一秒的输入没有归属。
        SyncForeground(NowMs());
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            // 停之前把最后一段交出去：退出/关闭采集时最多丢 1 秒，而不是丢掉整个未结算区间。
            CloseSegmentLocked(NowMs());
            _disposed = true;

            if (_hook != IntPtr.Zero)
            {
                UnhookWinEvent(_hook);
                _hook = IntPtr.Zero;
            }

            _timer?.Dispose();
            _timer = null;
        }

        SystemEvents.SessionSwitch -= OnSessionSwitch;
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
    }

    /// <summary>当前前台应用；Keyana 自己在前台时为 null。供测试与状态显示使用。</summary>
    public string? CurrentApp
    {
        get
        {
            lock (_gate)
            {
                return _currentApp;
            }
        }
    }

    private void OnTick()
    {
        var now = NowMs();
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            // 机器睡过 / 消息泵卡过：把断档之前那一段结掉，断档之后重新开始，
            // 不能让睡眠的八小时算成前台时间。
            if (now - _lastTickMs > MaxTickGapMs)
            {
                CloseSegmentLocked(Math.Min(_lastTickMs, now));
                _segmentStartMs = now;
                _active = false;
            }

            _lastTickMs = now;

            if (_suspended)
            {
                return;
            }

            SyncForegroundLocked(now);

            var idle = GetIdleMilliseconds();
            if (_active)
            {
                // 到点先把这一段交出去；心跳只有 1 秒，最多多算 1 秒闲置时间。
                CloseSegmentLocked(now);
                if (idle >= IdleCutoffMs)
                {
                    _active = false;
                }
            }
            else if (idle < IdleCutoffMs)
            {
                // 重新有输入：从这一刻接着记，中间那段空白不计。
                _active = true;
                _segmentStartMs = now;
            }
        }
    }

    private void OnWinEvent(
        IntPtr hook, uint eventType, IntPtr hwnd, int idObject, int idChild, uint thread, uint time)
    {
        if (eventType != EventSystemForeground)
        {
            return;
        }

        var now = NowMs();
        lock (_gate)
        {
            if (_disposed || _suspended)
            {
                return;
            }

            SyncForegroundLocked(now);
            if (_active)
            {
                CloseSegmentLocked(now);
            }
        }
    }

    /// <summary>读取前台窗口，必要时切换当前应用。调用方必须持有 <see cref="_gate"/>。</summary>
    private void SyncForeground(long nowMs)
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            SyncForegroundLocked(nowMs);
        }
    }

    /// <summary>
    /// 丢掉当前归属并通知录制器。锁屏 / 睡眠恢复后调用：那段时间里的前台窗口
    /// 可能已经换了，继续沿用旧值会把新一段输入记到上一个应用头上。
    /// </summary>
    private void ClearAttributionLocked()
    {
        if (_currentApp is null)
        {
            return;
        }

        _currentApp = null;
        _onAppChanged(null);
    }

    private void SyncForegroundLocked(long nowMs)
    {
        var hwnd = GetForegroundWindow();
        if (hwnd == _lastForegroundWindow && hwnd != IntPtr.Zero)
        {
            return;
        }

        _lastForegroundWindow = hwnd;
        var app = ResolveForegroundApp(hwnd);
        if (string.Equals(app, _currentApp, StringComparison.Ordinal))
        {
            return;
        }

        // 先结掉旧应用的区间，再换新值：切换瞬间按下的键归旧应用（Alt+Tab 本身也是这样）。
        CloseSegmentLocked(nowMs);
        _currentApp = app;
        _segmentStartMs = nowMs;
        _onAppChanged(app);
    }

    /// <summary>
    /// 把从 <see cref="_segmentStartMs"/> 到指定时刻的区间交给录制器。调用方必须持有锁。
    ///
    /// 只有「正在计时」（<see cref="_active"/>）才交：闲置截断之后 <see cref="_segmentStartMs"/>
    /// 停在截断点，若这里无条件结算，锁屏/退出时会把整段闲置时间当成前台时间补记上去。
    /// </summary>
    private void CloseSegmentLocked(long endMs)
    {
        if (_active && _currentApp is { } app && endMs > _segmentStartMs)
        {
            _onSpan(app, _segmentStartMs, endMs);
        }

        _segmentStartMs = Math.Max(_segmentStartMs, endMs);
    }

    private void OnSessionSwitch(object sender, SessionSwitchEventArgs eventArgs)    {
        var now = NowMs();
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            switch (eventArgs.Reason)
            {
                case SessionSwitchReason.SessionLock:
                case SessionSwitchReason.ConsoleDisconnect:
                case SessionSwitchReason.RemoteDisconnect:
                    CloseSegmentLocked(now);
                    _suspended = true;
                    break;

                case SessionSwitchReason.SessionUnlock:
                case SessionSwitchReason.ConsoleConnect:
                case SessionSwitchReason.RemoteConnect:
                    _suspended = false;
                    _active = true;
                    _segmentStartMs = now;
                    _lastTickMs = now;
                    // 锁屏期间前台窗口可能已经换了：清掉旧归属，等下一次心跳重新解析，
                    // 否则解锁后的第一秒会算到锁屏前那个应用头上。
                    _lastForegroundWindow = IntPtr.Zero;
                    ClearAttributionLocked();
                    break;
            }
        }
    }

    private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs eventArgs)
    {
        var now = NowMs();
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            if (eventArgs.Mode == PowerModes.Suspend)
            {
                CloseSegmentLocked(now);
                _suspended = true;
            }
            else if (eventArgs.Mode == PowerModes.Resume)
            {
                _suspended = false;
                _active = true;
                _segmentStartMs = now;
                _lastTickMs = now;
                _lastForegroundWindow = IntPtr.Zero;
                ClearAttributionLocked();
            }
        }
    }

    private static long NowMs() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    /// <summary>系统级空闲毫秒数：最后一次键鼠输入距现在多久。</summary>
    private static uint GetIdleMilliseconds()
    {
        var info = new LastInputInfo { cbSize = (uint)Marshal.SizeOf<LastInputInfo>() };
        if (!GetLastInputInfo(ref info))
        {
            // 读不到就当作一直有输入：宁可多记，也不要把整段时间悄悄吞掉。
            return 0;
        }

        // 两个都是 32 位 tick，无符号相减天然处理 49.7 天的回绕。
        return unchecked((uint)Environment.TickCount - info.dwTime);
    }

    /// <summary>
    /// 解析窗口所属应用。拿不到返回 <see cref="AppIdentity.Unknown"/>；
    /// 窗口属于 Keyana 自己时返回 null（不记，也不占榜）。
    /// </summary>
    private static string? ResolveForegroundApp(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero)
        {
            return null;
        }

        var pid = GetWindowProcessId(hwnd);
        if (pid == 0)
        {
            return AppIdentity.Unknown;
        }

        if (pid == Environment.ProcessId)
        {
            return null;
        }

        var processName = TryGetProcessName(pid);

        // UWP 的顶层窗口属于 ApplicationFrameHost，真实应用在它的子窗口里。
        // 不记窗口标题也能区分：子窗口的进程就是应用自己。
        if (string.Equals(processName, "ApplicationFrameHost", StringComparison.OrdinalIgnoreCase))
        {
            var hostedPid = FindHostedProcessId(hwnd, pid);
            if (hostedPid != 0)
            {
                processName = TryGetProcessName(hostedPid) ?? processName;
                if (hostedPid == Environment.ProcessId)
                {
                    return null;
                }
            }
        }

        return processName is null ? AppIdentity.Unknown : AppIdentity.FromProcessName(processName);
    }

    private static string? TryGetProcessName(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return process.ProcessName;
        }
        catch (Exception)
        {
            // 提权进程、反作弊保护、进程刚好退出：都归入 unknown，不影响采集本身。
            return null;
        }
    }

    private static int GetWindowProcessId(IntPtr hwnd)
    {
        GetWindowThreadProcessId(hwnd, out var pid);
        return (int)pid;
    }

    private static int FindHostedProcessId(IntPtr parent, int hostPid)
    {
        var fallback = 0;
        EnumChildWindows(parent, (child, _) =>
        {
            var pid = GetWindowProcessId(child);
            if (pid == 0 || pid == hostPid)
            {
                return true;
            }

            var className = new StringBuilder(64);
            GetClassName(child, className, className.Capacity);
            if (className.ToString().Contains("CoreWindow", StringComparison.OrdinalIgnoreCase))
            {
                fallback = pid;
                return false;
            }

            if (fallback == 0)
            {
                fallback = pid;
            }

            return true;
        }, IntPtr.Zero);
        return fallback;
    }

    private delegate void WinEventDelegate(
        IntPtr hook, uint eventType, IntPtr hwnd, int idObject, int idChild, uint thread, uint time);

    [StructLayout(LayoutKind.Sequential)]
    private struct LastInputInfo
    {
        public uint cbSize;
        public uint dwTime;
    }

    private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr parameter);

    [DllImport("user32.dll")]
    private static extern IntPtr SetWinEventHook(
        uint eventMin, uint eventMax, IntPtr module, WinEventDelegate callback,
        uint processId, uint threadId, uint flags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWinEvent(IntPtr hook);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetLastInputInfo(ref LastInputInfo info);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumChildWindows(IntPtr parent, EnumWindowsProc callback, IntPtr parameter);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hwnd, StringBuilder className, int maxCount);
}
