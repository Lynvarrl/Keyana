namespace Keyana.Core;

/// <summary>
/// 「打字场景」的键位白名单：只保留打字时真正用到的主键区按键——字母、数字、
/// 主键区标点，以及 Space / Backspace / Enter / Tab。
///
/// <para>
/// 排除修饰键（含 Shift / CapsLock / Ctrl / Alt / Win）、功能键、导航键、小键盘、
/// 扩展键、OEM 102 与全部鼠标 / 滚轮键。这是展示层筛选，数据库里的计数一个都不动。
/// </para>
/// <para>
/// 注意：现有聚合数据无法区分带 Ctrl / Alt / Win 的组合键（Ctrl+C 里的 C 仍会被计入），
/// 白名单只能按物理键位过滤，不能声称排除快捷键，界面须如实说明。
/// </para>
/// </summary>
public static class TypingKeySet
{
    private static readonly HashSet<KeyId> TypingKeys =
    [
        // 26 个字母（枚举里字母并非连续排列，必须逐个列出）。
        KeyId.A, KeyId.B, KeyId.C, KeyId.D, KeyId.E, KeyId.F, KeyId.G, KeyId.H,
        KeyId.I, KeyId.J, KeyId.K, KeyId.L, KeyId.M, KeyId.N, KeyId.O, KeyId.P,
        KeyId.Q, KeyId.R, KeyId.S, KeyId.T, KeyId.U, KeyId.V, KeyId.W, KeyId.X,
        KeyId.Y, KeyId.Z,

        // 10 个主键区数字。
        KeyId.Digit1, KeyId.Digit2, KeyId.Digit3, KeyId.Digit4, KeyId.Digit5,
        KeyId.Digit6, KeyId.Digit7, KeyId.Digit8, KeyId.Digit9, KeyId.Digit0,

        // 11 个主键区标点。
        KeyId.Grave, KeyId.Minus, KeyId.Equal, KeyId.LeftBracket, KeyId.RightBracket,
        KeyId.Backslash, KeyId.Semicolon, KeyId.Apostrophe, KeyId.Comma, KeyId.Period,
        KeyId.Slash,

        // 4 个打字常用的控制键。
        KeyId.Space, KeyId.Backspace, KeyId.Enter, KeyId.Tab,
    ];

    /// <summary>白名单内的全部键位（共 51 个）。</summary>
    public static IReadOnlySet<KeyId> All => TypingKeys;

    /// <summary>该键是否属于打字键。</summary>
    public static bool Contains(KeyId id) => TypingKeys.Contains(id);

    /// <summary>
    /// 生成一份只保留打字键的计数：白名单外的键全部清零，返回与输入等长的新数组。
    /// 纯展示层操作，不修改输入数组，也不触碰任何存储。
    /// </summary>
    public static ulong[] Filter(IReadOnlyList<ulong> counts)
    {
        ArgumentNullException.ThrowIfNull(counts);
        var filtered = new ulong[counts.Count];
        foreach (var key in TypingKeys)
        {
            var index = (int)key;
            if ((uint)index < (uint)counts.Count)
            {
                filtered[index] = counts[index];
            }
        }

        return filtered;
    }
}