using Keyana.Core;

namespace Keyana.App.Apps;

/// <summary>
/// 应用名的**展示**映射。存储层只存原始键（<c>devenv</c>、<c>chrome</c>），
/// 这里把常见的几个换成好看点的名字。
///
/// <para>
/// 映射刻意只放在界面层：一旦把别名写进数据库主键，以后改一次显示名、
/// 或者用户自己改一次偏好，同一个应用在历史里就会断成两条记录。
/// 认不出来的键直接首字母大写显示——宁可显示 <c>Wemeet</c>，也不要猜错。
/// </para>
/// </summary>
public static class AppDisplayNames
{
    private static readonly Dictionary<string, string> Aliases = new(StringComparer.Ordinal)
    {
        ["devenv"] = "Visual Studio",
        ["code"] = "VS Code",
        ["chrome"] = "Chrome",
        ["msedge"] = "Edge",
        ["firefox"] = "Firefox",
        ["brave"] = "Brave",
        ["explorer"] = "文件资源管理器",
        ["windowsterminal"] = "Windows Terminal",
        ["powershell"] = "PowerShell",
        ["cmd"] = "命令提示符",
        ["wechat"] = "微信",
        ["weixin"] = "微信",
        ["qq"] = "QQ",
        ["discord"] = "Discord",
        ["steam"] = "Steam",
        ["steamwebhelper"] = "Steam",
        ["notepad"] = "记事本",
        ["notepad++"] = "Notepad++",
        ["sublime_text"] = "Sublime Text",
        ["idea64"] = "IntelliJ IDEA",
        ["rider64"] = "Rider",
        ["pycharm64"] = "PyCharm",
        ["photoshop"] = "Photoshop",
        ["obs64"] = "OBS Studio",
        ["vlc"] = "VLC",
        ["spotify"] = "Spotify",
        ["gamebar"] = "Xbox Game Bar",
        ["applicationframefound"] = "UWP 应用（未识别）",
    };

    public static string Resolve(string appKey)
    {
        if (AppIdentity.IsUnknown(appKey))
        {
            return "未知应用";
        }

        if (Aliases.TryGetValue(appKey, out var alias))
        {
            return alias;
        }

        // 兜底：首字母大写。不要做「去掉数字后缀」这类猜测——
        // game2.exe 和 game.exe 是两个不同的程序。
        return appKey.Length == 0
            ? "未知应用"
            : char.ToUpperInvariant(appKey[0]) + appKey[1..];
    }
}
