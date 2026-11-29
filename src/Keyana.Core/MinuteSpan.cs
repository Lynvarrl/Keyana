namespace Keyana.Core;

/// <summary>
/// 把一段连续时间按整分钟切开。
///
/// 前台应用是"区间"事件（从切到这个窗口，到切走），而存储是"分钟桶"，两者边界
/// 只在极少数情况下刚好对齐。所有跨分钟的计算都走这里，保证同一段区间不会在
/// 两个调用点被切出不一样的结果。
/// </summary>
public static class MinuteSpan
{
    public const long MinuteMilliseconds = 60_000;

    /// <summary>
    /// 把 <c>[startUnixMs, endUnixMs)</c> 按分钟切分，逐段回调
    /// <c>(分钟起点毫秒, 该段毫秒数)</c>。空区间不回调。
    /// </summary>
    public static void Split(long startUnixMs, long endUnixMs, Action<long, long> onSegment)
    {
        ArgumentNullException.ThrowIfNull(onSegment);

        if (startUnixMs < 0)
        {
            startUnixMs = 0;
        }

        var cursor = startUnixMs;
        while (cursor < endUnixMs)
        {
            var minuteStart = cursor - (cursor % MinuteMilliseconds);
            var segmentEnd = Math.Min(endUnixMs, minuteStart + MinuteMilliseconds);

            // segmentEnd 一定大于 cursor：cursor 落在 [minuteStart, minuteStart + 60s) 内。
            onSegment(minuteStart, segmentEnd - cursor);
            cursor = segmentEnd;
        }
    }

    /// <summary>把毫秒时间戳向下取整到所属分钟的起点（秒）。</summary>
    public static long ToMinuteStartSeconds(long unixMs)
    {
        if (unixMs <= 0)
        {
            return 0;
        }

        return (unixMs - (unixMs % MinuteMilliseconds)) / 1000;
    }
}
