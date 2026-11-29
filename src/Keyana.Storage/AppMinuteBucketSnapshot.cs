using Keyana.Core;

namespace Keyana.Storage;

/// <summary>
/// 一个「分钟 × 应用」的聚合行。
///
/// <para>
/// <see cref="ForegroundMs"/> 是这个应用在该分钟内**在前台**的毫秒数，
/// 与按键次数（<see cref="Counts"/>）互相独立：一直在前台但一个字没敲的分钟，
/// 也会有一行 <c>Counts</c> 全零、<c>ForegroundMs</c> 接近 60000 的记录。
/// 应用页的「前台时长」就是它求和，「活跃时长」是只取有输入的那部分。
/// </para>
/// <para>
/// 两种时长都不从「行数 × 60 秒」推：无输入的分钟不会凭空多出一行，
/// 而在前台只待了 3 秒的分钟也不能算成 60 秒。
/// </para>
/// </summary>
public sealed record AppMinuteBucketSnapshot(
    long BucketStartUtc,
    string AppName,
    uint[] Counts,
    long ForegroundMs,
    long WheelDistanceUp,
    long WheelDistanceDown)
{
    public ulong TotalCount
    {
        get
        {
            var total = 0UL;
            foreach (var count in Counts)
            {
                total = checked(total + count);
            }

            return total;
        }
    }

    public AppMinuteBucketSnapshot Copy() => new(
        BucketStartUtc,
        AppName,
        (uint[])Counts.Clone(),
        ForegroundMs,
        WheelDistanceUp,
        WheelDistanceDown);
}

/// <summary>应用维度采集的固定口径。两个阈值都不做成设置项：用户感知不到差别，却要多一套测试。</summary>
public static class AppTrackingPolicy
{
    /// <summary>
    /// 一分钟内该应用的前台时长不足 3 秒就整行丢弃（连同它收到的按键）。
    /// 这些按键仍然算进全局：总览是"忠实记录敲了多少"，应用页是"哪些输入值得分析"。
    /// </summary>
    public const int MinimumForegroundMs = 3000;

    /// <summary>
    /// 应用页允许查询的最大跨度。只查分钟表、没有日汇总，再长的范围会明显变慢；
    /// 要放开到「全部」需要先有 app 维度的日汇总表（见 ROADMAP）。
    /// </summary>
    public static readonly TimeSpan MaxQueryRange = TimeSpan.FromDays(90);
}
