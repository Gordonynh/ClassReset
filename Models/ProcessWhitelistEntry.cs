using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace ClassIsland.ClassReset.Models;

/// <summary>白名单规则的匹配对象。</summary>
public enum WhitelistMatchMode
{
    /// <summary>进程名（不含 .exe）。</summary>
    ProcessName,

    /// <summary>窗口标题，按包含匹配。</summary>
    WindowTitle,

    /// <summary>可执行文件完整路径，按包含匹配。</summary>
    ExecutablePath
}

/// <summary>
/// 用户自定义进程白名单里的一条规则。
/// </summary>
/// <remarks>
/// 存储形式是一行字符串，带前缀区分匹配对象：
/// <list type="bullet">
/// <item><c>进程名:xxx</c>（也可省略前缀，直接写进程名；带 .exe 会自动去掉）</item>
/// <item><c>标题:xxx</c> —— 窗口标题里含这段文字就算命中</item>
/// <item><c>路径:xxx</c> —— 可执行文件完整路径里含这段文字就算命中</item>
/// </list>
/// 英文前缀 <c>name:</c> / <c>title:</c> / <c>path:</c> 同样认。
/// 值里可以用 <c>*</c> 通配（例如 <c>进程名:Seewo*</c>）。
/// </remarks>
public sealed class ProcessWhitelistEntry
{
    public WhitelistMatchMode Mode { get; }
    public string Value { get; }

    private readonly bool _wildcard;
    private readonly Regex? _pattern;

    private ProcessWhitelistEntry(WhitelistMatchMode mode, string value)
    {
        Mode = mode;
        Value = value;
        _wildcard = value.Contains('*');
        if (_wildcard)
        {
            _pattern = new Regex(
                "^" + Regex.Escape(value).Replace("\\*", ".*") + "$",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        }
    }

    /// <summary>解析一条规则；空行或格式不对返回 null。</summary>
    public static ProcessWhitelistEntry? Parse(string? raw)
    {
        var text = (raw ?? string.Empty).Trim();
        if (text.Length == 0)
        {
            return null;
        }

        var mode = WhitelistMatchMode.ProcessName;
        var colon = text.IndexOf(':');
        if (colon > 0)
        {
            var prefix = text[..colon].Trim();
            var rest = text[(colon + 1)..].Trim();
            if (TryParsePrefix(prefix, out var parsed))
            {
                mode = parsed;
                text = rest;
            }
        }

        // 没写前缀但明显是个路径，按路径处理——直接把 exe 全路径粘进来也能用。
        if (mode == WhitelistMatchMode.ProcessName &&
            (text.Contains('\\') || text.Contains('/')))
        {
            mode = WhitelistMatchMode.ExecutablePath;
        }

        text = text.Trim('"', '\'', ' ');
        if (text.Length == 0)
        {
            return null;
        }

        var value = mode == WhitelistMatchMode.ProcessName && !text.Contains('*')
            ? StripExe(text)
            : text;

        return string.IsNullOrEmpty(value) ? null : new ProcessWhitelistEntry(mode, value);
    }

    /// <summary>把整张表解析一遍，跳过无效项，重复项只留一条。</summary>
    public static List<ProcessWhitelistEntry> ParseAll(IEnumerable<string>? raw)
    {
        var result = new List<ProcessWhitelistEntry>();
        if (raw is null)
        {
            return result;
        }

        foreach (var item in raw)
        {
            if (Parse(item) is not { } entry)
            {
                continue;
            }

            if (!result.Any(x => x.Mode == entry.Mode &&
                                 string.Equals(x.Value, entry.Value, StringComparison.OrdinalIgnoreCase)))
            {
                result.Add(entry);
            }
        }

        return result;
    }

    /// <summary>
    /// 这条规则是否命中。三个参数里用不到的传 null 即可。
    /// </summary>
    public bool Matches(string? processName, string? windowTitle, string? executablePath)
    {
        string? target = Mode switch
        {
            WhitelistMatchMode.ProcessName => StripExe(processName),
            WhitelistMatchMode.WindowTitle => windowTitle,
            WhitelistMatchMode.ExecutablePath => executablePath,
            _ => null
        };

        if (string.IsNullOrEmpty(target))
        {
            return false;
        }

        return _wildcard
            ? _pattern!.IsMatch(target)
            : target.Contains(Value, StringComparison.OrdinalIgnoreCase);
    }

    public override string ToString() => Mode switch
    {
        WhitelistMatchMode.WindowTitle => $"标题:{Value}",
        WhitelistMatchMode.ExecutablePath => $"路径:{Value}",
        _ => $"进程名:{Value}"
    };

    private static bool TryParsePrefix(string prefix, out WhitelistMatchMode mode)
    {
        switch (prefix)
        {
            case "进程名" or "进程" or "name" or "exe" or "process":
                mode = WhitelistMatchMode.ProcessName;
                return true;
            case "标题" or "窗口标题" or "title":
                mode = WhitelistMatchMode.WindowTitle;
                return true;
            case "路径" or "可执行文件" or "path":
                mode = WhitelistMatchMode.ExecutablePath;
                return true;
            default:
                mode = WhitelistMatchMode.ProcessName;
                return false;
        }
    }

    private static string? StripExe(string? name)
    {
        var text = name?.Trim();
        if (string.IsNullOrEmpty(text))
        {
            return null;
        }

        return text.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? text[..^4] : text;
    }
}
