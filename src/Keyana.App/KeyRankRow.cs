namespace Keyana.App;

/// <summary>分析页排行榜的一行。占比是 0～100 的百分数，直接给进度条用。</summary>
public sealed class KeyRankRow
{
    public required int Rank { get; init; }

    public required string DisplayName { get; init; }

    public required string Category { get; init; }

    public required ulong Count { get; init; }

    public required double Share { get; init; }

    /// <summary>每千键频率（仅打字场景排行填充）；为 null 时右列回退到百分比占比。</summary>
    public double? PerMille { get; init; }

    public string CountText => Count.ToString("N0");

    public string ShareText => Share >= 10 ? $"{Share:F1}%" : $"{Share:F2}%";

    /// <summary>排行右列文本：打字场景显示每千键频率（‰），其余场景显示百分比占比。</summary>
    public string FrequencyText => PerMille is { } value ? $"{value:F1}‰" : ShareText;
}
