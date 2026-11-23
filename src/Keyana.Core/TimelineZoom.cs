namespace Keyana.Core;

/// <summary>
/// 时段详情（放大镜）里的视野与粒度换算：把「一天中的一段时间」收敛成合法视野，
/// 并决定这段时间里每块画几分钟。
///
/// 纯计算，不碰界面——这样「拖选半个块」「缩到零长度」「撞到边界」这些边界情况都能直接测。
/// </summary>
public static class TimelineZoom
{
    /// <summary>一天的总分钟数。</summary>
    public const int MinuteCount = 24 * 60;

    /// <summary>可选的每块分钟数，全部整除 60。</summary>
    public static readonly int[] Buckets = [1, 2, 5, 10, 15, 30, 60];

    /// <summary>视野里最多画多少块：再密下去块就细得看不清了。</summary>
    public const int MaxBlocks = 180;

    /// <summary>视野最小长度（分钟）：小于一小时才用得上「一分钟一块」。</summary>
    public const int MinViewportMinutes = 10;

    /// <summary>
    /// 按视野长度挑一个合适的粒度：让块数不超过 <see cref="MaxBlocks"/>。
    /// 24 小时 → 10 分钟（144 块）；6 小时 → 2 分钟（180 块）；1 小时 → 1 分钟（60 块）。
    /// </summary>
    public static int BucketFor(int viewportMinutes)
    {
        foreach (var bucket in Buckets)
        {
            if (viewportMinutes / bucket <= MaxBlocks)
            {
                return bucket;
            }
        }

        return Buckets[^1];
    }

    /// <summary>
    /// 把任意区间收敛成合法视野：限制在一天之内、至少 <see cref="MinViewportMinutes"/> 分钟、
    /// 两端吸附到块边界（否则会出现「半个块」，颜色和次数都说不清）。
    /// </summary>
    public static (int Start, int End) Normalize(int startMinute, int endMinute, int bucketMinutes)
    {
        var bucket = Math.Clamp(bucketMinutes, 1, MinuteCount);
        var start = Math.Clamp(startMinute, 0, MinuteCount - bucket);
        var end = Math.Clamp(endMinute, 0, MinuteCount);

        if (end - start < MinViewportMinutes)
        {
            end = Math.Min(MinuteCount, start + Math.Max(MinViewportMinutes, bucket));
            start = Math.Max(0, end - Math.Max(MinViewportMinutes, bucket));
        }

        start = start / bucket * bucket;
        end = Math.Min(MinuteCount, ((end + bucket - 1) / bucket) * bucket);
        if (end <= start)
        {
            end = Math.Min(MinuteCount, start + bucket);
        }

        return (start, end);
    }

    /// <summary>平移视野：长度不变，撞到一天的两端就停住。</summary>
    public static (int Start, int End) Pan(int startMinute, int endMinute, int deltaMinutes)
    {
        var length = Math.Clamp(endMinute - startMinute, 1, MinuteCount);
        var start = Math.Clamp(startMinute + deltaMinutes, 0, MinuteCount - length);
        return (start, start + length);
    }

    /// <summary>把视野比例地缩放到某个中心点（供 +/- 缩放使用）。</summary>
    public static (int Start, int End) Scale(int startMinute, int endMinute, double factor, int bucketMinutes)
    {
        var center = (startMinute + endMinute) / 2d;
        var length = Math.Max(MinViewportMinutes, (endMinute - startMinute) * factor);
        var start = (int)Math.Round(center - (length / 2));
        var end = (int)Math.Round(center + (length / 2));
        return Normalize(start, end, Math.Min(bucketMinutes, BucketFor((int)Math.Round(length))));
    }
}
