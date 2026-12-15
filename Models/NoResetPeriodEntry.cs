using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace ClassIsland.ClassReset.Models;

/// <summary>不还原时间段的重复频率。</summary>
public enum NoResetRepeat
{
    /// <summary>按指定的周几每天重复。</summary>
    Daily,

    /// <summary>每周一次；实际生效日由「周几」决定，没写周几就等同每天。</summary>
    Weekly,

    /// <summary>每月的同一天；必须写起始日期，用它的「日」作为每月重复日。</summary>
    Monthly,

    /// <summary>只生效一次，命中之后不再生效。</summary>
    Once
}

/// <summary>
/// 自定义「这段时间不自动还原」。
/// </summary>
/// <remarks>
/// 写法：<c>09:00-11:30 周一二三 2026-12-01~2026-12-31 每周</c>。
/// 第一段是起止时刻（结束早于开始表示跨零点）；后面三段依次是周几、生效日期范围、重复频率，
/// 都可以省略——省略周几就是每天，省略日期就是长期有效，省略频率就是每天重复。
/// 周几也可以写 <c>工作日</c>、<c>周末</c> 或 <c>1,3,5</c>；频率可写 每天 / 每周 / 每月 / 一次。
/// </remarks>
public sealed class NoResetPeriodEntry
{
    public TimeSpan Start { get; }
    public TimeSpan End { get; }

    /// <summary>1 = 周一 … 7 = 周日；空集表示不挑周几。</summary>
    public HashSet<int> Days { get; }

    public DateTime? From { get; }
    public DateTime? To { get; }
    public NoResetRepeat Repeat { get; }

    private NoResetPeriodEntry(TimeSpan start, TimeSpan end, HashSet<int> days,
        DateTime? from, DateTime? to, NoResetRepeat repeat)
    {
        Start = start;
        End = end;
        Days = days;
        From = from;
        To = to;
        Repeat = repeat;
    }

    /// <summary>规范化文本，同时用作「一次」规则的去重键。</summary>
    public string Key
    {
        get
        {
            var days = Days.Count == 0 ? "*" : string.Join(",", Days.OrderBy(x => x).Select(DayName));
            var range = From is null && To is null
                ? "*"
                : $"{(From is null ? "*" : From.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))}~" +
                  (To is null ? "*" : To.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
            var repeat = Repeat switch
            {
                NoResetRepeat.Weekly => "每周",
                NoResetRepeat.Monthly => "每月",
                NoResetRepeat.Once => "一次",
                _ => "每天"
            };
            return $"{Start:hh\\:mm}-{End:hh\\:mm} {days} {range} {repeat}";
        }
    }

    /// <summary>解析一条规则，格式不对返回 null。</summary>
    public static NoResetPeriodEntry? Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var value = text.Trim()
            .Replace('：', ':').Replace('－', '-').Replace('—', '-').Replace('–', '-')
            .Replace('～', '~').Replace('，', ',').Replace('、', ',');

        var parts = value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0)
        {
            return null;
        }

        var clock = parts[0].Split('-', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (clock.Length != 2 ||
            ResetSettings.ParseTimePoint(clock[0]) is not { } start ||
            ResetSettings.ParseTimePoint(clock[1]) is not { } end)
        {
            return null;
        }

        var days = new HashSet<int>();
        DateTime? from = null;
        DateTime? to = null;
        var repeat = NoResetRepeat.Daily;

        foreach (var part in parts.Skip(1))
        {
            if (TryParseRepeat(part, out var parsedRepeat))
            {
                repeat = parsedRepeat;
            }
            else if (TryParseRange(part, out var parsedFrom, out var parsedTo))
            {
                from = parsedFrom;
                to = parsedTo;
            }
            else if (TryParseDays(part, out var parsedDays))
            {
                days = parsedDays;
            }
            else
            {
                return null;
            }
        }

        // 每月必须知道「每月几号」，否则这条规则没有意义。
        if (repeat == NoResetRepeat.Monthly && from is null)
        {
            return null;
        }

        return new NoResetPeriodEntry(start, end, days, from, to, repeat);
    }

    /// <summary>解析全部规则，丢掉写错的。</summary>
    public static List<NoResetPeriodEntry> ParseAll(IEnumerable<string>? texts)
    {
        var result = new List<NoResetPeriodEntry>();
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

    /// <summary>现在是否落在这条规则里。<paramref name="used"/> 记录已经消耗掉的「一次」规则。</summary>
    public bool IsActive(DateTime now, ISet<string> used)
    {
        if (From is { } from && now.Date < from.Date)
        {
            return false;
        }

        if (To is { } to && now.Date > to.Date)
        {
            return false;
        }

        if (Days.Count > 0 && !Days.Contains(IsoDay(now.DayOfWeek)))
        {
            return false;
        }

        if (!InWindow(now.TimeOfDay))
        {
            return false;
        }

        if (Repeat == NoResetRepeat.Monthly && (From is null || now.Day != From.Value.Day))
        {
            return false;
        }

        if (Repeat == NoResetRepeat.Once && used.Contains(Key))
        {
            return false;
        }

        return true;
    }

    /// <summary>列表里有没有规则现在生效。</summary>
    public static bool IsAnyActive(IEnumerable<string>? texts, ISet<string> used, DateTime now) =>
        ParseAll(texts).Any(x => x.IsActive(now, used));

    private bool InWindow(TimeSpan time) =>
        End >= Start
            ? time >= Start && time < End
            : time >= Start || time < End;

    private static int IsoDay(DayOfWeek day) => day == DayOfWeek.Sunday ? 7 : (int)day;

    private static bool TryParseRepeat(string text, out NoResetRepeat repeat)
    {
        switch (text)
        {
            case "每天": case "每日": case "daily":
                repeat = NoResetRepeat.Daily;
                return true;
            case "每周": case "weekly":
                repeat = NoResetRepeat.Weekly;
                return true;
            case "每月": case "monthly":
                repeat = NoResetRepeat.Monthly;
                return true;
            case "一次": case "仅一次": case "once":
                repeat = NoResetRepeat.Once;
                return true;
            default:
                repeat = NoResetRepeat.Daily;
                return false;
        }
    }

    private static bool TryParseDays(string text, out HashSet<int> days)
    {
        days = [];
        if (text is "*" or "每天" or "不限" or "all")
        {
            return true;
        }

        if (text is "工作日")
        {
            days.UnionWith([1, 2, 3, 4, 5]);
            return true;
        }

        if (text is "周末")
        {
            days.UnionWith([6, 7]);
            return true;
        }

        var body = text;
        if (body.StartsWith("周") || body.StartsWith("星期"))
        {
            body = body.StartsWith("周") ? body[1..] : body[2..];
            if (body.Length == 0)
            {
                return false;
            }

            var range = body.Split(new[] { '至', '到', '-', '~' }, StringSplitOptions.RemoveEmptyEntries);
            if (range.Length == 2 && DayNumber(range[0]) is { } a && DayNumber(range[1]) is { } b)
            {
                for (var d = a; d <= b; d++)
                {
                    days.Add(d);
                }
                return days.Count > 0;
            }

            foreach (var ch in body)
            {
                if (DayNumber(ch.ToString()) is not { } day)
                {
                    return false;
                }
                days.Add(day);
            }
            return days.Count > 0;
        }

        if (text.Length is > 0 and <= 7 && text.All(char.IsDigit))
        {
            foreach (var ch in text)
            {
                var d = ch - '0';
                if (d is < 1 or > 7)
                {
                    return false;
                }
                days.Add(d);
            }
            return days.Count > 0;
        }

        return false;
    }

    private static int? DayNumber(string text) => text switch
    {
        "一" or "1" => 1,
        "二" or "2" => 2,
        "三" or "3" => 3,
        "四" or "4" => 4,
        "五" or "5" => 5,
        "六" or "6" => 6,
        "日" or "天" or "7" => 7,
        _ => null
    };

    private static string DayName(int day) => day switch
    {
        1 => "周一", 2 => "周二", 3 => "周三", 4 => "周四",
        5 => "周五", 6 => "周六", 7 => "周日",
        _ => day.ToString(CultureInfo.InvariantCulture)
    };

    private const string DateFormat = "yyyy-MM-dd";

    private static bool TryParseRange(string text, out DateTime? from, out DateTime? to)
    {
        from = null;
        to = null;
        if (!text.Contains('~') && !text.Contains('-'))
        {
            return false;
        }

        var parts = text.Split('~', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 1)
        {
            if (!DateTime.TryParseExact(parts[0], DateFormat, CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out var single))
            {
                return false;
            }
            from = to = single;
            return true;
        }

        if (parts.Length != 2)
        {
            return false;
        }

        if (parts[0] != "*")
        {
            if (!DateTime.TryParseExact(parts[0], DateFormat, CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out var start))
            {
                return false;
            }
            from = start;
        }

        if (parts[1] != "*")
        {
            if (!DateTime.TryParseExact(parts[1], DateFormat, CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out var end))
            {
                return false;
            }
            to = end;
        }

        return true;
    }

    public override string ToString() => Key;
}
