using System;
using System.Collections.Generic;
using System.Linq;

namespace ClassIsland.ClassReset.Models;

/// <summary>
/// 指定哪两节课之间的课间不做自动复原。
/// </summary>
/// <remarks>
/// 写法：<c>2-3</c> 表示第 2 节下课到第 3 节上课之间不还原；<c>2</c> 表示第 2 节下课后的课间一律不还原；
/// <c>*</c> 表示所有课间都不还原。课序号从 1 开始，按课表里第几节正课算（不含课间）。
/// </remarks>
public sealed class BreakSkipEntry
{
    /// <summary>前一节课的序号（1 起）。0 表示所有课间。</summary>
    public int From { get; }

    /// <summary>后一节课的序号（1 起）。0 表示不挑下一节。</summary>
    public int To { get; }

    /// <summary>是不是「所有课间」。</summary>
    public bool IsAll => From == 0 && To == 0;

    private BreakSkipEntry(int from, int to)
    {
        From = from;
        To = to;
    }

    /// <summary>解析一条规则，格式不对返回 null。</summary>
    public static BreakSkipEntry? Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var value = text.Trim()
            .Replace('－', '-').Replace('—', '-').Replace('–', '-')
            .Replace('～', '-').Replace('~', '-');

        if (value is "*" or "全部" or "所有")
        {
            return new BreakSkipEntry(0, 0);
        }

        var parts = value.Split('-', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 1 && int.TryParse(parts[0], out var only) && only > 0)
        {
            return new BreakSkipEntry(only, 0);
        }

        if (parts.Length == 2 && int.TryParse(parts[0], out var from) &&
            int.TryParse(parts[1], out var to) && from > 0 && to > 0)
        {
            return new BreakSkipEntry(from, to);
        }

        return null;
    }

    /// <summary>解析全部规则，丢掉写错的。</summary>
    public static List<BreakSkipEntry> ParseAll(IEnumerable<string>? texts)
    {
        var result = new List<BreakSkipEntry>();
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

    /// <summary>这一条规则是否命中给定的课间。课序号 1 起，next 为 0 表示当天最后一节下课。</summary>
    public bool Matches(int prevClass, int nextClass)
    {
        if (IsAll)
        {
            return true;
        }

        return From == prevClass && (To == 0 || To == nextClass);
    }

    /// <summary>列表里有没有规则命中这个课间。</summary>
    public static bool IsMatch(IEnumerable<string>? texts, int prevClass, int nextClass) =>
        ParseAll(texts).Any(x => x.Matches(prevClass, nextClass));

    public override string ToString() => IsAll ? "*" : To == 0 ? From.ToString() : $"{From}-{To}";
}
