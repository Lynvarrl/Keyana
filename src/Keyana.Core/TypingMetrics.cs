namespace Keyana.Core;

/// <summary>
/// 「打字场景」的派生指标，全部来自实测计数，不依赖任何指法假设：
/// <list type="bullet">
/// <item><see cref="PerMille"/>：每个键位每千次打字按键中的出现次数（归一化键频）；</item>
/// <item><see cref="BackspaceRate"/>：退格纠错率 = Backspace 次数 ÷ 打字键总次数（0～1）。</item>
/// </list>
///
/// <para>
/// 输入约定为<b>已经过 <see cref="TypingKeySet.Filter"/> 过滤</b>的打字键向量，
/// 因此 <see cref="Total"/> 与各项分母都只含打字键。空数据 / 全零数据返回全零，
/// 不抛异常、不除零。
/// </para>
/// <para>
/// 刻意不做左右手 / 各手指负荷：聚合数据只知道「哪个键被按了多少次」，不知道哪根手指按的，
/// 那类指标只是「键位分布 × 标准指法假设」的理论归属，与用户实际怎么输入无关。
/// </para>
/// </summary>
/// <param name="Total">打字键总次数（过滤后向量求和）。</param>
/// <param name="PerMille">逐键每千键频率，与输入向量等长；总量为 0 时全零。</param>
/// <param name="BackspaceRate">退格纠错率，0～1 的小数；总量为 0 时为 0。</param>
public sealed record TypingMetrics(ulong Total, IReadOnlyList<double> PerMille, double BackspaceRate)
{
    /// <summary>由打字键计数向量计算指标。调用方应先用 <see cref="TypingKeySet.Filter"/> 过滤。</summary>
    public static TypingMetrics Compute(IReadOnlyList<ulong> counts)
    {
        ArgumentNullException.ThrowIfNull(counts);

        var total = 0UL;
        foreach (var count in counts)
        {
            total = checked(total + count);
        }

        var perMille = new double[counts.Count];
        if (total == 0)
        {
            return new TypingMetrics(0, perMille, 0);
        }

        for (var index = 0; index < counts.Count; index++)
        {
            perMille[index] = counts[index] * 1000d / total;
        }

        var backspaceIndex = (int)KeyId.Backspace;
        var backspace = (uint)backspaceIndex < (uint)counts.Count ? counts[backspaceIndex] : 0UL;
        var backspaceRate = backspace * 1d / total;

        return new TypingMetrics(total, perMille, backspaceRate);
    }
}