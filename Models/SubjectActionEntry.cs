using System;
using System.Collections.Generic;
using System.Linq;

namespace ClassIsland.ClassReset.Models;

/// <summary>一步复原动作。</summary>
public enum ResetActionKind
{
    CloseApps,
    EjectDrives,
    CleanDesktop,
    RestoreMissing,
    RestoreIcons
}

/// <summary>
/// 某个科目下要执行哪些复原动作。
/// </summary>
/// <remarks>
/// 写法：<c>科目:关程序,弹U盘,清桌面,补图标,排位置</c>。
/// 冒号后列出的是<b>要执行</b>的动作，没列的就不做；
/// <c>全部</c> 表示五步全做，<c>无</c> 表示一步也不做（等同于跳过这个科目，但会记一条日志）。
/// 科目名支持 <c>*</c> 通配，方便「体育*」这种一整类。
/// </remarks>
public sealed class SubjectActionEntry
{
    public string Subject { get; }
    public HashSet<ResetActionKind> Actions { get; }

    private SubjectActionEntry(string subject, HashSet<ResetActionKind> actions)
    {
        Subject = subject;
        Actions = actions;
    }

    private static readonly (string Key, ResetActionKind Kind)[] Keys =
    [
        ("关程序", ResetActionKind.CloseApps),
        ("关应用", ResetActionKind.CloseApps),
        ("关闭程序", ResetActionKind.CloseApps),
        ("弹U盘", ResetActionKind.EjectDrives),
        ("弹u盘", ResetActionKind.EjectDrives),
        ("弹出U盘", ResetActionKind.EjectDrives),
        ("弹出u盘", ResetActionKind.EjectDrives),
        ("清桌面", ResetActionKind.CleanDesktop),
        ("清理桌面", ResetActionKind.CleanDesktop),
        ("补图标", ResetActionKind.RestoreMissing),
        ("补齐图标", ResetActionKind.RestoreMissing),
        ("补缺失", ResetActionKind.RestoreMissing),
        ("排位置", ResetActionKind.RestoreIcons),
        ("恢复位置", ResetActionKind.RestoreIcons),
        ("图标位置", ResetActionKind.RestoreIcons)
    ];

    /// <summary>解析一条规则。格式不对返回 null。</summary>
    public static SubjectActionEntry? Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var trimmed = text.Trim();
        var colon = trimmed.IndexOfAny([':', '：']);
        if (colon <= 0 || colon == trimmed.Length - 1)
        {
            return null;
        }

        var subject = trimmed[..colon].Trim();
        var body = trimmed[(colon + 1)..].Trim();
        if (subject.Length == 0 || body.Length == 0)
        {
            return null;
        }

        HashSet<ResetActionKind> actions;
        if (string.Equals(body, "全部", StringComparison.OrdinalIgnoreCase))
        {
            actions = Enum.GetValues<ResetActionKind>().ToHashSet();
        }
        else if (string.Equals(body, "无", StringComparison.OrdinalIgnoreCase))
        {
            actions = [];
        }
        else
        {
            actions = [];
            foreach (var token in body.Split(new[] { ',', '，', '+', '、' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var key = token.Trim();
                var found = Keys.FirstOrDefault(x =>
                    string.Equals(x.Key, key, StringComparison.OrdinalIgnoreCase));
                if (found.Key is null)
                {
                    return null;
                }

                actions.Add(found.Kind);
            }

            if (actions.Count == 0)
            {
                return null;
            }
        }

        return new SubjectActionEntry(subject, actions);
    }

    /// <summary>解析全部规则，丢掉格式不对的。</summary>
    public static List<SubjectActionEntry> ParseAll(IEnumerable<string>? texts)
    {
        var result = new List<SubjectActionEntry>();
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

    /// <summary>这个科目命中哪条规则。精确优先，其次通配；都不中返回 null。</summary>
    public static SubjectActionEntry? Find(IEnumerable<string>? texts, string? subject)
    {
        if (string.IsNullOrEmpty(subject))
        {
            return null;
        }

        var rules = ParseAll(texts);
        var exact = rules.FirstOrDefault(x =>
            string.Equals(x.Subject, subject, StringComparison.OrdinalIgnoreCase));
        if (exact is not null)
        {
            return exact;
        }

        return rules.FirstOrDefault(x => x.Subject.Contains('*') && Matches(x.Subject, subject));
    }

    private static bool Matches(string pattern, string value)
    {
        var parts = pattern.Split('*', StringSplitOptions.None);
        var index = 0;
        foreach (var part in parts)
        {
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
        }

        return true;
    }

    private static readonly Dictionary<ResetActionKind, string> Canonical = new()
    {
        [ResetActionKind.CloseApps] = "关程序",
        [ResetActionKind.EjectDrives] = "弹U盘",
        [ResetActionKind.CleanDesktop] = "清桌面",
        [ResetActionKind.RestoreMissing] = "补图标",
        [ResetActionKind.RestoreIcons] = "排位置"
    };

    public override string ToString() =>
        $"{Subject}:{(Actions.Count == 0 ? "无" : string.Join(",",
            Enum.GetValues<ResetActionKind>().Where(Actions.Contains).Select(x => Canonical[x])))}";
}
