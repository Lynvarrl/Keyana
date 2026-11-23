namespace Keyana.Storage;

/// <summary>时段分布（按一天中的位置）相关的时间切分。</summary>
public static class TimeOfDayBuckets
{
    /// <summary>
    /// 一天的总分钟数，也是分钟级时段数组的长度。
    /// </summary>
    public const int MinuteCount = 24 * 60;

    /// <summary>
    /// 把 <c>[startUtc, endUtc)</c> 拆成「排除掉某一分钟之前 / 之后」两段，**自动跳过空段**。
    ///
    /// 当前这一分钟还留在内存里、没有落盘，查询时要把它排除，再单独补上实时计数。
    /// 但它可能正好贴着区间的两端（预设区间的结束时间通常就是「当前分钟 + 1 分钟」），
    /// 这时拆出来的两段里会有一段的起止相同——空区间会让仓库层直接抛「结束时间必须晚于开始时间」，
    /// 整个分钟级数据就再也取不到了（表现是细粒度一直退回十分钟档）。
    /// </summary>
    public static IReadOnlyList<(long StartUtc, long EndUtc)> SplitAroundMinute(
        long startUtc,
        long endUtc,
        long excludedMinuteUtc)
    {
        if (endUtc <= startUtc)
        {
            return [];
        }

        // 那一分钟不在区间内：不用拆，原样查一次。
        if (excludedMinuteUtc < startUtc || excludedMinuteUtc >= endUtc)
        {
            return [(startUtc, endUtc)];
        }

        var segments = new List<(long StartUtc, long EndUtc)>(2);

        if (excludedMinuteUtc > startUtc)
        {
            segments.Add((startUtc, excludedMinuteUtc));
        }

        var afterStart = excludedMinuteUtc + TimeBuckets.MinuteSeconds;
        if (afterStart < endUtc)
        {
            segments.Add((afterStart, endUtc));
        }

        return segments;
    }
}
