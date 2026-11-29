namespace Keyana.Storage;

/// <summary>
/// 应用页左侧列表的一行。
///
/// <para>
/// <see cref="ForegroundMs"/> 是「这个应用在前台的总时间」（含看视频、挂机在阈值内的部分）；
/// <see cref="ActiveMs"/> 只累计**有输入**的那些分钟，口径与总览页的「使用时长」一致。
/// 恒有 <c>ActiveMs ≤ ForegroundMs</c>。
/// </para>
/// </summary>
public sealed record AppUsage(
    string AppName,
    ulong TotalCount,
    long ForegroundMs,
    long ActiveMs)
{
    /// <summary>有输入的前台时长占总前台时长的比例，用来在列表里画输入密度。</summary>
    public double ActiveShare => ForegroundMs <= 0 ? 0 : (double)ActiveMs / ForegroundMs;
}
