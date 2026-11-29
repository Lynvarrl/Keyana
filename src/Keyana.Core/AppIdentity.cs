namespace Keyana.Core;

/// <summary>
/// 前台应用的规范化标识：**只用来做键，不负责展示**。
///
/// 存储层认的就是这里输出的小写进程名（去掉 <c>.exe</c> 与路径）。展示名（
/// <c>devenv</c> → 「Visual Studio」）属于界面层的别名映射：一旦把别名写进主键，
/// 改一次显示名就会让历史数据断成两截，同一个应用在库里变成两条记录。
/// </summary>
public static class AppIdentity
{
    /// <summary>
    /// 拿不到进程名时的落点。它是一行真实数据（会参与前台时长求和），
    /// 只是界面把它排除在应用列表与排名之外。
    /// </summary>
    public const string Unknown = "unknown";

    /// <summary>进程名称段的最大长度；超长的第三方进程名截断而不是拒绝。</summary>
    public const int MaxLength = 120;

    /// <summary>
    /// 从进程名（可能是完整路径、可能带 <c>.exe</c>）得到存储用的键。
    /// 拿不到就返回 <see cref="Unknown"/>，绝不返回空串。
    /// </summary>
    public static string FromProcessName(string? processName)
    {
        if (string.IsNullOrWhiteSpace(processName))
        {
            return Unknown;
        }

        var name = processName.Trim();

        // 有些调用点会直接塞进完整路径（例如 QueryFullProcessImageName 的结果）。
        var separator = name.LastIndexOfAny(['\\', '/']);
        if (separator >= 0 && separator < name.Length - 1)
        {
            name = name[(separator + 1)..];
        }

        if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            name = name[..^4];
        }

        return Normalize(name);
    }

    /// <summary>
    /// 从 AppUserModelID（<c>PackageFamilyName!AppId</c>）得到存储用的键。
    /// 目前只用到包族名部分：同一个包里的不同 App 极少同时是独立前台窗口，
    /// 合并它们比把 <c>!App</c> 也塞进主键更省事。
    /// </summary>
    public static string FromAppUserModelId(string? appUserModelId)
    {
        if (string.IsNullOrWhiteSpace(appUserModelId))
        {
            return Unknown;
        }

        var value = appUserModelId.Trim();
        var separator = value.IndexOf('!');
        if (separator >= 0)
        {
            // 形如 "!App" 的畸形值会剩下空串，交给 Normalize 归到 unknown。
            value = value[..separator];
        }

        return Normalize(value);
    }

    /// <summary>是否是无法识别应用的落点。</summary>
    public static bool IsUnknown(string? appName) =>
        string.IsNullOrEmpty(appName) || string.Equals(appName, Unknown, StringComparison.Ordinal);

    /// <summary>
    /// 小写 + 去掉首尾空白 + 截断。不做别名替换，不做空格替换：
    /// 进程名本身就是稳定的 ASCII，多余的处理只会在升级时改变键。
    /// </summary>
    private static string Normalize(string value)
    {
        var trimmed = value.Trim();
        if (trimmed.Length == 0)
        {
            return Unknown;
        }

        if (trimmed.Length > MaxLength)
        {
            trimmed = trimmed[..MaxLength];
        }

        return trimmed.ToLowerInvariant();
    }
}
