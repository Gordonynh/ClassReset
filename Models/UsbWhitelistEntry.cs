using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace ClassIsland.ClassReset.Models;

/// <summary>U 盘白名单的一条规则。</summary>
/// <remarks>
/// 三种写法：
/// <list type="bullet">
/// <item><c>标签:备课</c> —— 按卷标包含匹配</item>
/// <item><c>盘符:E</c> —— 按盘符匹配（大小写不敏感，冒号可省）</item>
/// <item><c>序列号:ABC123</c> —— 按卷序列号匹配</item>
/// </list>
/// 无前缀时按「包含」同时匹配标签和盘符——写 <c>备课</c> 就能放行卷标里有这两个字的盘。
/// 支持 <c>*</c> 通配。
/// </remarks>
public sealed class UsbWhitelistEntry
{
    public enum MatchMode { Any, Label, Drive, Serial }

    public MatchMode Mode { get; }
    public string Value { get; }

    private UsbWhitelistEntry(MatchMode mode, string value)
    {
        Mode = mode;
        Value = value;
    }

    public static UsbWhitelistEntry? Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var trimmed = text.Trim();
        var colon = trimmed.IndexOfAny([':', '：']);
        if (colon > 0 && colon < trimmed.Length - 1)
        {
            var prefix = trimmed[..colon].Trim();
            var value = trimmed[(colon + 1)..].Trim();
            if (value.Length == 0)
            {
                return null;
            }

            var mode = prefix switch
            {
                "标签" or "卷标" or "label" => MatchMode.Label,
                "盘符" or "drive" => MatchMode.Drive,
                "序列号" or "serial" => MatchMode.Serial,
                _ => MatchMode.Any
            };
            // 未知前缀当成「包含」匹配整条规则，别把用户输入直接丢掉。
            return new UsbWhitelistEntry(mode, mode == MatchMode.Any ? trimmed : value);
        }

        return trimmed.Length == 0 ? null : new UsbWhitelistEntry(MatchMode.Any, trimmed);
    }

    public static List<UsbWhitelistEntry> ParseAll(IEnumerable<string>? texts)
    {
        var result = new List<UsbWhitelistEntry>();
        if (texts is null)
        {
            return result;
        }

        foreach (var text in texts)
        {
            if (Parse(text) is { } entry)
            {
                result.Add(entry);
            }
        }

        return result;
    }

    /// <summary>这个盘是不是在白名单里。</summary>
    public bool Matches(DriveInfo drive, string serial)
    {
        var label = string.Empty;
        var root = string.Empty;
        try
        {
            label = drive.VolumeLabel ?? string.Empty;
            root = drive.Name.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch (Exception)
        {
            // 读不到就只判盘符，别因为一个盘读不出来就整体失败。
        }

        return Mode switch
        {
            MatchMode.Label => Wildcard(Value, label),
            MatchMode.Drive => Wildcard(Value, root),
            MatchMode.Serial => Wildcard(Value, serial),
            _ => Wildcard(Value, label) || Wildcard(Value, root) || Wildcard(Value, serial)
        };
    }

    private static bool Wildcard(string pattern, string value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return false;
        }

        if (!pattern.Contains('*'))
        {
            return value.IndexOf(pattern, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        var parts = pattern.Split('*', StringSplitOptions.None);
        var index = 0;
        for (var i = 0; i < parts.Length; i++)
        {
            var part = parts[i];
            if (part.Length == 0)
            {
                continue;
            }

            var at = value.IndexOf(part, index, StringComparison.OrdinalIgnoreCase);
            if (at < 0)
            {
                return false;
            }

            index = at + part.Length;
            if (i == parts.Length - 1 && index < value.Length && !pattern.EndsWith('*'))
            {
                return false;
            }
        }

        return true;
    }

    public override string ToString() => Mode switch
    {
        MatchMode.Label => $"标签:{Value}",
        MatchMode.Drive => $"盘符:{Value}",
        MatchMode.Serial => $"序列号:{Value}",
        _ => Value
    };
}
