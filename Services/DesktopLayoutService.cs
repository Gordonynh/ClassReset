using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32;
using ClassIsland.ClassReset.Interop;
using ClassIsland.ClassReset.Models;

namespace ClassIsland.ClassReset.Services;

/// <summary>桌面和基线的差异。</summary>
public sealed class DesktopDiff
{
    /// <summary>基线里没有、现在多出来的项目（完整路径）。</summary>
    public List<string> AddedPaths { get; } = [];

    /// <summary>
    /// 基线里有、现在不见了的项目。
    /// </summary>
    /// <remarks>
    /// 带上整个 <see cref="DesktopEntry"/> 而不只是名字，补齐时才知道
    /// 该从用户桌面还是公共桌面的备份里取，以及该建成文件还是文件夹。
    /// </remarks>
    public List<DesktopEntry> Missing { get; } = [];

    /// <summary>位置和基线对不上的图标名。</summary>
    public List<string> Moved { get; } = [];

    public bool HasChanges => AddedPaths.Count > 0 || Missing.Count > 0 || Moved.Count > 0;

    public string Summary
    {
        get
        {
            var parts = new List<string>();
            if (AddedPaths.Count > 0)
            {
                parts.Add($"新增 {AddedPaths.Count} 项");
            }

            if (Missing.Count > 0)
            {
                parts.Add($"缺少 {Missing.Count} 项");
            }

            if (Moved.Count > 0)
            {
                parts.Add($"{Moved.Count} 个图标移位");
            }

            return parts.Count == 0 ? "与基线一致" : string.Join("、", parts);
        }
    }
}

/// <summary>
/// 桌面布局的录入、比对与复原。
/// </summary>
/// <remarks>
/// <b>这个类里的每一道保险都不是过度设计。</b>桌面有可能落在共享目录、
/// 网络重定向路径或其它不支持回收站的位置上，而这类路径会短暂不可读。
/// 只要在它掉线时录了基线（此时枚举得到 0 项），等它回来，
/// 桌面上所有东西都会被判成「新增」——没有下面这些熔断，
/// 后果就是把用户的资料静默清空。
/// <para/>
/// 所以删除这条路径上，任何一项不确定都直接放弃并如实上报，绝不「尽力而为」。
/// </remarks>
internal sealed class DesktopLayoutService
{
    /// <summary>图标位置允许的误差（像素）。小幅抖动不算「被挪动」。</summary>
    private const int PositionTolerance = 4;

    /// <summary>数量熔断的硬上限。用户设得再高也不会超过这个数。</summary>
    private const int HardMaxItemsToRecycle = 100;

    /// <summary>单个文件超过这个大小就不动它。</summary>
    private const long MaxFileSizeBytes = 200L * 1024 * 1024;

    /// <summary>文件夹里的文件超过这么多个就不动它。</summary>
    private const int MaxFolderFiles = 200;

    /// <summary>文件夹总大小超过这么多就不动它。</summary>
    private const long MaxFolderBytes = 500L * 1024 * 1024;

    /// <summary>备份/补齐的数量硬上限。超过就整体放弃，避免异常状态下批量复制。</summary>
    private const int HardMaxBackupItems = 200;

    private readonly string _snapshotPath;

    /// <summary>桌面项目备份目录，就在插件配置目录下。</summary>
    private readonly string _backupFolder;

    /// <summary>历史备份目录。每次重录基线时把上一份存进去，按数量清理。</summary>
    private readonly string _historyFolder;

    public DesktopLayoutService(string pluginConfigFolder)
    {
        _snapshotPath = Path.Combine(pluginConfigFolder, "桌面基线.json");
        _backupFolder = Path.Combine(pluginConfigFolder, "桌面备份");
        _historyFolder = Path.Combine(pluginConfigFolder, "桌面备份历史");
        Snapshot = DesktopSnapshot.Load(_snapshotPath);
    }

    public DesktopSnapshot Snapshot { get; private set; }

    public bool HasBaseline => !Snapshot.IsEmpty;

    /// <summary>备份目录路径，设置页拿来告诉用户备份放在哪。</summary>
    public string BackupFolder => _backupFolder;

    /// <summary>备份目录里现在存了多少个第一级项目（文件与文件夹都算）。</summary>
    public int BackupCount
    {
        get
        {
            try
            {
                if (!Directory.Exists(_backupFolder))
                {
                    return 0;
                }

                var count = 0;
                foreach (var sub in new[] { "用户", "公共" })
                {
                    var dir = Path.Combine(_backupFolder, sub);
                    if (Directory.Exists(dir))
                    {
                        count += Directory.EnumerateFileSystemEntries(dir).Count();
                    }
                }

                return count;
            }
            catch (Exception)
            {
                return 0;
            }
        }
    }

    public static string UserDesktop => Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);

    public static string PublicDesktop => Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory);

    /// <summary>上一次比对/复原时被安全闸拦下的原因。为空表示没被拦。</summary>
    public string? LastSafetyBlock { get; private set; }

    /// <summary>
    /// 桌面所在位置到底能不能用回收站。
    /// </summary>
    /// <remarks>
    /// 设置页要如实告诉用户「会不会真的删」，就得走和执行时同一套判断。
    /// <b>不能拿 <c>DriveInfo.DriveType</c> 顶替</b>——重解析点指向网络位置时，
    /// DriveType 照样报 <c>Fixed</c>，照它显示会给出「能删」这个错误结论。
    /// </remarks>
    public static bool CanRecycleOnDesktop => CanUseRecycleBin(UserDesktop);

    #region 录入基线

    /// <summary>
    /// 把当前桌面状态录成新的基线。
    /// </summary>
    /// <returns>录入失败时返回 null，并在 <see cref="LastSafetyBlock"/> 里说明原因。</returns>
    public DesktopSnapshot? Capture()
    {
        LastSafetyBlock = null;

        var entries = EnumerateEntries();

        // 共享盘掉线时枚举会得到空表。这时候录基线是灾难的起点——
        // 盘回来之后所有东西都会被当成「新增」。宁可不录。
        if (entries.Count == 0)
        {
            LastSafetyBlock = "读不到桌面内容（共享盘可能未挂载），未录入基线";
            return null;
        }

        var snapshot = new DesktopSnapshot
        {
            CapturedAt = DateTime.Now,
            MachineName = Environment.MachineName,
            UserSid = SafeUserSid(),
            UserDesktopPath = UserDesktop,
            PublicDesktopPath = PublicDesktop,
            Entries = entries
        };

        var positions = DesktopIcons.Read();
        snapshot.HasIconPositions = positions.Count > 0;
        foreach (var p in positions)
        {
            snapshot.IconPositions[p.Name] = new IconPoint { X = p.X, Y = p.Y };
        }

        snapshot.Save(_snapshotPath);
        Snapshot = snapshot;
        return snapshot;
    }

    #endregion

    #region 比对

    /// <summary>把当前桌面和基线比一比。</summary>
    public DesktopDiff Compare()
    {
        var diff = new DesktopDiff();
        if (!HasBaseline || !PassesIdentityCheck(out _))
        {
            // 没录过基线、或者基线不是这台机器/这个用户的，无从比较。
            return diff;
        }

        var current = EnumerateEntries();
        if (current.Count == 0)
        {
            // 读不到任何东西，多半是盘掉了，不是「桌面被清空了」。
            return diff;
        }

        var baseline = Snapshot.Entries.Select(x => (x.Name, x.IsPublic)).ToHashSet();
        foreach (var entry in current)
        {
            if (!baseline.Contains((entry.Name, entry.IsPublic)))
            {
                var root = entry.IsPublic ? PublicDesktop : UserDesktop;
                diff.AddedPaths.Add(Path.Combine(root, entry.Name));
            }
        }

        var currentNames = current.Select(x => (x.Name, x.IsPublic)).ToHashSet();
        foreach (var entry in Snapshot.Entries)
        {
            if (!currentNames.Contains((entry.Name, entry.IsPublic)))
            {
                diff.Missing.Add(entry);
            }
        }

        if (Snapshot.HasIconPositions)
        {
            foreach (var p in DesktopIcons.Read())
            {
                if (Snapshot.IconPositions.TryGetValue(p.Name, out var want) &&
                    (Math.Abs(want.X - p.X) > PositionTolerance || Math.Abs(want.Y - p.Y) > PositionTolerance))
                {
                    diff.Moved.Add(p.Name);
                }
            }
        }

        return diff;
    }

    #endregion

    #region 复原

    /// <summary>
    /// 复原桌面：新增的项目丢进回收站，图标位置摆回基线。
    /// </summary>
    public List<string> Restore(ResetSettings settings)
    {
        var actions = new List<string>();
        LastSafetyBlock = null;

        if (!HasBaseline)
        {
            return actions;
        }

        if (!PassesIdentityCheck(out var why))
        {
            LastSafetyBlock = why;
            actions.Add($"桌面操作已跳过：{why}");
            return actions;
        }

        var diff = Compare();

        if (settings.RecycleNewDesktopItems && diff.AddedPaths.Count > 0)
        {
            actions.AddRange(RecycleAdded(diff.AddedPaths, settings));
        }

        if (settings.RestoreIconPositions && Snapshot.HasIconPositions)
        {
            var wanted = Snapshot.IconPositions.ToDictionary(kv => kv.Key, kv => (kv.Value.X, kv.Value.Y));
            var restored = DesktopIcons.Restore(wanted);
            if (restored > 0)
            {
                actions.Add($"已恢复 {restored} 个图标位置");
            }
        }

        return actions;
    }

    /// <summary>
    /// 把新增项目移到回收站。层层设闸，任何一条不满足就只上报不动手。
    /// </summary>
    /// <remarks>
    /// <b>数量熔断曾经算错过，导致这个功能实际上从没删过东西。</b>
    /// 老版本的上限是 <c>Math.Min(10, Math.Max(1, 基线项目数 / 4))</c>；
    /// 基线只有十来项时上限会被算成 <b>2</b>，
    /// 学生只要多放 3 个东西就整批「只上报不删除」。
    /// 熔断的本意是防「基线坏了导致误删一整个桌面」，那是个绝对量的问题，
    /// 和基线本身有多少项没有关系，所以现在直接用
    /// <see cref="ResetSettings.MaxRecycleItems"/> 这个绝对值。
    /// </remarks>
    private List<string> RecycleAdded(List<string> added, ResetSettings settings)
    {
        var actions = new List<string>();

        // 闸 1：数量熔断。一次冒出一大堆「新增」，多半是基线出了问题，不是学生真放了这么多。
        var limit = Math.Clamp(settings.MaxRecycleItems, 1, HardMaxItemsToRecycle);
        if (added.Count > limit)
        {
            LastSafetyBlock = $"新增 {added.Count} 项，超过上限 {limit}";
            actions.Add($"新增 {added.Count} 项，超过上限 {limit}，仅记录不删除");
            return actions;
        }

        // 闸 2：选了「回收站」但它不可用时才拦。
        // 移动模式绕开 Shell 回收站，直接删除本来就不经过它，都不受这道闸约束。
        // 老版本判据是启发式的（解析真实路径 + 看盘符类型），明明有回收站也判不可用，
        // 结果清理从来不生效；现在改成真问系统，并且只在真的选了回收站时才影响流程。
        if (settings.CleanMode == DesktopCleanMode.RecycleBin && !CanUseRecycleBin(UserDesktop))
        {
            LastSafetyBlock = "桌面所在位置不支持回收站";
            actions.Add($"新增 {added.Count} 项，未处理（当前选择「回收站」但该位置不支持；" +
                        "可改选「移动到指定文件夹」或「直接删除」）");
            return actions;
        }

        var safe = new List<string>();
        var skipped = new List<string>();
        foreach (var path in added)
        {
            var name = Path.GetFileName(path);

            if (Directory.Exists(path))
            {
                // 闸 3：文件夹单独一个开关，而且体量必须先量过再动。
                if (!settings.RecycleNewDesktopFolders)
                {
                    skipped.Add($"{name}（文件夹，未开启清理）");
                    continue;
                }

                if (!IsFolderSmallEnough(path, out var why))
                {
                    skipped.Add($"{name}（{why}）");
                    continue;
                }

                safe.Add(path);
                continue;
            }

            if (!File.Exists(path))
            {
                continue;
            }

            // 闸 4：大文件不动。快捷方式（.lnk）本身就是几 KB 的文件，走的也是这条路径。
            try
            {
                var size = new FileInfo(path).Length;
                if (size > MaxFileSizeBytes)
                {
                    skipped.Add($"{name}（{size / 1024 / 1024} MB，超出上限）");
                    continue;
                }
            }
            catch (Exception)
            {
                skipped.Add($"{name}（无法读取大小）");
                continue;
            }

            safe.Add(path);
        }

        if (skipped.Count > 0)
        {
            actions.Add($"跳过 {skipped.Count} 项：{string.Join("、", skipped.Take(5))}");
        }

        if (safe.Count == 0)
        {
            return actions;
        }

        // 三种处理方式在设置里单选，这里只走选中的那一条，没有隐藏的互相覆盖。
        List<string> moved;
        string how;
        switch (settings.CleanMode)
        {
            case DesktopCleanMode.MoveToFolder:
                var folder = TrashFolderPath(settings);
                moved = RecycleBin.MoveToFolder(safe, folder);
                how = $"已移到「{folder}」";
                break;
            case DesktopCleanMode.DeletePermanently:
                moved = RecycleBin.Delete(safe);
                how = "已删除";
                break;
            default:
                moved = RecycleBin.Send(safe);
                how = "已移入回收站";
                break;
        }

        if (moved.Count == safe.Count)
        {
            actions.Add($"{how} {moved.Count} 项");
            return actions;
        }

        // 没全部成功。公共桌面要管理员权限，这是最常见的原因，得说出来而不是静默吞掉。
        var failed = safe.Where(x => !moved.Contains(x)).ToList();
        var needsAdmin = !string.IsNullOrEmpty(PublicDesktop) &&
                         failed.Any(x => x.StartsWith(PublicDesktop, StringComparison.OrdinalIgnoreCase));
        var reason = needsAdmin ? "（公共桌面需要管理员权限）" : string.Empty;

        // 失败就如实上报，绝不偷偷降级成永久删除——
        // 选了「回收站」却把东西永久删掉，是用户完全没有预期的事。
        actions.Add(moved.Count > 0
            ? $"{how} {moved.Count} 项，失败 {failed.Count} 项{reason}"
            : $"处理失败 {failed.Count} 项{reason}");
        if (needsAdmin)
        {
            LastSafetyBlock = "公共桌面上的项目需要管理员权限才能删除";
        }

        return actions;
    }

    /// <summary>
    /// 文件夹小到可以安全丢进回收站吗。
    /// </summary>
    /// <remarks>
    /// 递归数一遍文件数和总字节。任何一项超限、或者中途读不动，都判为「不能动」——
    /// 文件夹的体量不可预知，宁可漏做。
    /// </remarks>
    private static bool IsFolderSmallEnough(string path, out string why)
    {
        why = string.Empty;
        try
        {
            var files = 0;
            var bytes = 0L;
            foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
            {
                files++;
                if (files > MaxFolderFiles)
                {
                    why = $"超过 {MaxFolderFiles} 个文件";
                    return false;
                }

                bytes += new FileInfo(file).Length;
                if (bytes > MaxFolderBytes)
                {
                    why = $"超过 {MaxFolderBytes / 1024 / 1024} MB";
                    return false;
                }
            }

            return true;
        }
        catch (Exception ex)
        {
            why = $"无法读取:{ex.GetType().Name}";
            return false;
        }
    }

    #endregion

    #region 备份与补齐

    /// <summary>一次桌面备份的结果。</summary>
    public sealed class BackupResult
    {
        /// <summary>成功备份的项目数。</summary>
        public int BackedUp { get; set; }

        /// <summary>跳过的项目及原因。</summary>
        public List<string> Skipped { get; } = [];

        /// <summary>整体失败原因；为空表示备份流程正常走完。</summary>
        public string? Error { get; set; }

        public string Summary => Error is not null
            ? $"备份失败：{Error}"
            : $"已备份 {BackedUp} 项" + (Skipped.Count > 0 ? $"，跳过 {Skipped.Count} 项" : string.Empty);
    }

    /// <summary>
    /// 把基线里的桌面项目复制进插件目录下的「桌面备份」。
    /// </summary>
    /// <remarks>
    /// 每次都整目录重建，避免旧基线留下的文件混进新备份。
    /// 这个目录是插件自己的，删它不会碰到桌面上任何东西。
    /// <para/>
    /// 和清理那条路径一样，任何一项不确定就跳过并如实上报，
    /// 绝不「尽力而为」地复制一个不完整的东西回去。
    /// </remarks>
    public BackupResult BackupBaseline()
    {
        var result = new BackupResult();

        if (!HasBaseline)
        {
            result.Error = "未录入基线";
            return result;
        }

        if (!PassesIdentityCheck(out var why))
        {
            result.Error = why;
            return result;
        }

        // 数量熔断：桌面项目多到这个份上，多半是环境异常，不备份。
        if (Snapshot.Entries.Count > HardMaxBackupItems)
        {
            result.Error = $"基线有 {Snapshot.Entries.Count} 项，超过上限 {HardMaxBackupItems}";
            return result;
        }

        // 重录前把上一份存档。保留份数由设置决定，0 表示不存档。
        // 存档失败不影响这次备份——历史只是「后悔药」，当前备份才是干活用的。
        var keep = Math.Clamp(ResetSettings.Current.BackupKeepCount, 0, 50);
        if (keep > 0 && Directory.Exists(_backupFolder))
        {
            try
            {
                Directory.CreateDirectory(_historyFolder);
                var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
                var target = Path.Combine(_historyFolder, stamp);
                // 同一秒内重录两次时给个序号，别覆盖上一份。
                var suffix = 1;
                while (Directory.Exists(target))
                {
                    target = Path.Combine(_historyFolder, $"{stamp}-{suffix++}");
                }

                CopyFolder(_backupFolder, target);
            }
            catch (Exception ex)
            {
                result.Skipped.Add($"历史备份失败（{ex.GetType().Name}）");
            }
        }

        try
        {
            if (Directory.Exists(_backupFolder))
            {
                Directory.Delete(_backupFolder, recursive: true);
            }

            Directory.CreateDirectory(Path.Combine(_backupFolder, "用户"));
            Directory.CreateDirectory(Path.Combine(_backupFolder, "公共"));
        }
        catch (Exception ex)
        {
            result.Error = $"无法准备备份目录：{ex.Message}";
            return result;
        }

        foreach (var entry in Snapshot.Entries)
        {
            var root = entry.IsPublic ? PublicDesktop : UserDesktop;
            var source = Path.Combine(root, entry.Name);
            var dest = Path.Combine(_backupFolder, entry.IsPublic ? "公共" : "用户", entry.Name);

            try
            {
                if (Directory.Exists(source))
                {
                    if (!IsFolderSmallEnough(source, out var folderWhy))
                    {
                        result.Skipped.Add($"{entry.Name}（{folderWhy}）");
                        continue;
                    }

                    CopyFolder(source, dest);
                }
                else if (File.Exists(source))
                {
                    if (!IsFileSmallEnough(source, out var fileWhy))
                    {
                        result.Skipped.Add($"{entry.Name}（{fileWhy}）");
                        continue;
                    }

                    File.Copy(source, dest, overwrite: true);
                }
                else
                {
                    result.Skipped.Add($"{entry.Name}（源文件已不存在）");
                    continue;
                }

                result.BackedUp++;
            }
            catch (Exception ex)
            {
                result.Skipped.Add($"{entry.Name}（{ex.GetType().Name}）");
            }
        }

        PruneHistory(keep);
        return result;
    }

    /// <summary>历史备份里有几份。</summary>
    public int HistoryCount
    {
        get
        {
            try
            {
                return Directory.Exists(_historyFolder)
                    ? Directory.EnumerateDirectories(_historyFolder).Count()
                    : 0;
            }
            catch (Exception)
            {
                return 0;
            }
        }
    }

    /// <summary>
    /// 按设置保留最近 N 份历史备份，多出来的从最旧的开始删。
    /// </summary>
    /// <returns>删掉了几份。</returns>
    public int PruneHistory()
    {
        var keep = Math.Clamp(ResetSettings.Current.BackupKeepCount, 0, 50);
        return PruneHistory(keep);
    }

    private int PruneHistory(int keep)
    {
        try
        {
            if (!Directory.Exists(_historyFolder))
            {
                return 0;
            }

            // 目录名是 yyyyMMdd-HHmmss[-n]，字典序就是时间序。
            var dirs = Directory.EnumerateDirectories(_historyFolder)
                .OrderByDescending(Path.GetFileName, StringComparer.Ordinal)
                .Skip(keep)
                .ToList();
            var removed = 0;
            foreach (var dir in dirs)
            {
                try
                {
                    Directory.Delete(dir, recursive: true);
                    removed++;
                }
                catch (Exception)
                {
                    // 删不掉就留着，下次再试。不能因为一份旧备份删不掉就中断。
                }
            }

            return removed;
        }
        catch (Exception)
        {
            return 0;
        }
    }

    /// <summary>
    /// 从备份补齐被删掉的桌面项目。
    /// </summary>
    /// <remarks>
    /// 只补 <see cref="Compare"/> 判为缺失的那些，且目标已经存在时一律跳过——
    /// 期间可能有人又把它放回去了，覆盖会毁掉刚放回来的东西。
    /// 补齐之后图标位置由下一步单独摆回，这里不碰位置。
    /// </remarks>
    public List<string> RestoreMissing(ResetSettings settings)
    {
        var actions = new List<string>();
        LastSafetyBlock = null;

        if (!HasBaseline)
        {
            return actions;
        }

        if (!PassesIdentityCheck(out var why))
        {
            LastSafetyBlock = why;
            actions.Add($"补齐跳过：{why}");
            return actions;
        }

        if (!Directory.Exists(_backupFolder))
        {
            return actions;
        }

        var missing = Compare().Missing;
        if (missing.Count == 0)
        {
            return actions;
        }

        // 数量熔断：一次冒出大量「缺失」多半是盘掉了或基线坏了，不批量复制。
        var limit = Math.Clamp(settings.MaxRecycleItems, 1, HardMaxBackupItems);
        if (missing.Count > limit)
        {
            LastSafetyBlock = $"缺失 {missing.Count} 项，超过上限 {limit}";
            actions.Add($"缺失 {missing.Count} 项，超过上限 {limit}，仅记录不补齐");
            return actions;
        }

        var restored = 0;
        var skipped = new List<string>();
        foreach (var entry in missing)
        {
            var root = entry.IsPublic ? PublicDesktop : UserDesktop;
            if (string.IsNullOrEmpty(root) || !Directory.Exists(root))
            {
                skipped.Add($"{entry.Name}（桌面目录不可访问）");
                continue;
            }

            var target = Path.Combine(root, entry.Name);
            if (File.Exists(target) || Directory.Exists(target))
            {
                // 判缺失之后又出现了。绝不覆盖。
                skipped.Add($"{entry.Name}（目标已存在）");
                continue;
            }

            var source = Path.Combine(_backupFolder, entry.IsPublic ? "公共" : "用户", entry.Name);
            try
            {
                if (entry.IsDirectory)
                {
                    if (!Directory.Exists(source))
                    {
                        skipped.Add($"{entry.Name}（无备份）");
                        continue;
                    }

                    if (!IsFolderSmallEnough(source, out var folderWhy))
                    {
                        skipped.Add($"{entry.Name}（{folderWhy}）");
                        continue;
                    }

                    CopyFolder(source, target);
                }
                else
                {
                    if (!File.Exists(source))
                    {
                        skipped.Add($"{entry.Name}（无备份）");
                        continue;
                    }

                    if (!IsFileSmallEnough(source, out var fileWhy))
                    {
                        skipped.Add($"{entry.Name}（{fileWhy}）");
                        continue;
                    }

                    // 双保险：即便复制过程中目标突然出现，也不覆盖它。
                    File.Copy(source, target, overwrite: false);
                }

                restored++;
            }
            catch (Exception ex)
            {
                skipped.Add($"{entry.Name}（{ex.GetType().Name}）");
            }
        }

        if (restored > 0)
        {
            actions.Add($"已从备份补齐 {restored} 项");
        }

        if (skipped.Count > 0)
        {
            actions.Add($"跳过 {skipped.Count} 项：{string.Join("、", skipped.Take(5))}");
        }

        return actions;
    }

    /// <summary>单个文件小到可以备份/补齐吗。</summary>
    private static bool IsFileSmallEnough(string path, out string why)
    {
        why = string.Empty;
        try
        {
            var size = new FileInfo(path).Length;
            if (size > MaxFileSizeBytes)
            {
                why = $"{size / 1024 / 1024} MB，超出上限";
                return false;
            }

            return true;
        }
        catch (Exception)
        {
            why = "无法读取大小";
            return false;
        }
    }

    /// <summary>递归复制文件夹，只复制内容，不动任何元数据。</summary>
    private static void CopyFolder(string source, string dest)
    {
        Directory.CreateDirectory(dest);
        foreach (var file in Directory.EnumerateFiles(source))
        {
            var name = Path.GetFileName(file);
            if (string.Equals(name, "desktop.ini", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            File.Copy(file, Path.Combine(dest, name), overwrite: true);
        }

        foreach (var dir in Directory.EnumerateDirectories(source))
        {
            CopyFolder(dir, Path.Combine(dest, Path.GetFileName(dir)));
        }
    }

    #endregion

    #region 安全检查

    /// <summary>
    /// 基线是不是这台机器、这个用户、这些路径录的。
    /// </summary>
    /// <remarks>
    /// 换了机器或换了用户还拿旧基线去删东西，等于拿别人的清单删自己的文件。
    /// 老基线（没记这些字段）一律放行，但只影响比对，删除那边还有数量熔断兜着。
    /// </remarks>
    private bool PassesIdentityCheck(out string reason)
    {
        reason = string.Empty;

        if (!string.IsNullOrEmpty(Snapshot.MachineName) &&
            !string.Equals(Snapshot.MachineName, Environment.MachineName, StringComparison.OrdinalIgnoreCase))
        {
            reason = "基线来自另一台电脑";
            return false;
        }

        var sid = SafeUserSid();
        if (!string.IsNullOrEmpty(Snapshot.UserSid) && !string.IsNullOrEmpty(sid) &&
            !string.Equals(Snapshot.UserSid, sid, StringComparison.OrdinalIgnoreCase))
        {
            reason = "基线来自另一个 Windows 用户";
            return false;
        }

        if (!string.IsNullOrEmpty(Snapshot.UserDesktopPath) &&
            !string.Equals(Snapshot.UserDesktopPath, UserDesktop, StringComparison.OrdinalIgnoreCase))
        {
            reason = "桌面目录与录入时不一致";
            return false;
        }

        if (string.IsNullOrEmpty(UserDesktop) || !Directory.Exists(UserDesktop))
        {
            reason = "当前无法访问桌面目录";
            return false;
        }

        return true;
    }

    /// <summary>
    /// 这个路径能不能进回收站。
    /// </summary>
    /// <remarks>
    /// <b>不能只看盘符类型。</b>桌面若是一个指向网络位置的重解析点，
    /// <c>Path.GetPathRoot</c> 给出本地盘符、<c>DriveInfo.DriveType</c> 报 <c>Fixed</c>——
    /// 看起来是本地固定盘，而 <c>GetFinalPathNameByHandle</c> 解出来是 <c>\?\UNC\...</c>。
    /// 网络路径没有回收站，往那儿「删除」就是<b>永久删除</b>。
    /// <para/>
    /// 也不能只靠 <c>ResolveFinalPath</c>：C 盘在目录被占用、权限受限这类情况下
    /// <c>CreateFile</c> 会失败，老版本直接判「回收站不可用」，于是系统盘的桌面
    /// 清理整批不干活。现在解析失败只是回退到原始路径，继续用
    /// <c>SHQueryRecycleBin</c> 真问系统，而不是当场判死刑。
    /// </remarks>
    private static bool CanUseRecycleBin(string path)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return false;
            }

            // 设了「不将文件移到回收站」时，所有盘的 FOF_ALLOWUNDO 都会变成永久删除。
            if (IsRecycleBinGloballyDisabled())
            {
                return false;
            }

            var real = ResolveFinalPath(path);

            // 解析成功且指向网络位置：没有回收站，坚决不碰。
            if (real is not null &&
                (real.StartsWith(UncPrefix, StringComparison.OrdinalIgnoreCase) ||
                 real.StartsWith(NetworkPrefix, StringComparison.Ordinal)))
            {
                return false;
            }

            // 解析失败就用原始路径，不再直接返回 false。
            var stripped = real is not null && real.StartsWith(LongPathPrefix, StringComparison.Ordinal)
                ? real[4..]
                : real ?? path;
            var root = Path.GetPathRoot(stripped);
            if (string.IsNullOrEmpty(root))
            {
                return false;
            }

            // 原始路径本身就是 UNC（解析失败时）也要排除。
            if (root.StartsWith(NetworkPrefix, StringComparison.Ordinal))
            {
                return false;
            }

            // 这些检测只在 Windows 上有意义。
            if (!OperatingSystem.IsWindows())
            {
                return false;
            }

            // 真问系统：这个盘的回收站在不在、配额是不是被清零。
            // C 盘这两项都可能被改过，光看 DriveType 一无所知。
            return RecycleBinEnabled(root) && !IsRecycleBinQuotaZero(root);
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>注册表里是否设了「不将文件移到回收站，直接删除」。</summary>
    private static bool IsRecycleBinGloballyDisabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Explorer\BitBucket");
            return key?.GetValue("NukeOnDelete") is int nuke && nuke != 0;
        }
        catch (Exception)
        {
            // 读不到就当作没禁用：后面 SHQueryRecycleBin 还会再确认一次。
            return false;
        }
    }

    /// <summary>该盘的回收站配额是不是被设成了 0（等于禁用）。</summary>
    private static bool IsRecycleBinQuotaZero(string root)
    {
        try
        {
            var name = new StringBuilder(256);
            if (!GetVolumeNameForVolumeMountPoint(root, name, (uint)name.Capacity))
            {
                // 拿不到卷 GUID 就不猜，交给 SHQueryRecycleBin 定夺。
                return false;
            }

            var text = name.ToString();
            var open = text.IndexOf('{');
            var close = text.IndexOf('}');
            if (open < 0 || close <= open)
            {
                return false;
            }

            using var key = Registry.CurrentUser.OpenSubKey(
                $@"Software\Microsoft\Windows\CurrentVersion\Explorer\BitBucket\Volume\{text[(open + 1)..close]}");
            return key?.GetValue("MaxCapacity") is int max && max == 0;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>用 SHQueryRecycleBin 真问系统该盘的回收站是否可用。</summary>
    private static bool RecycleBinEnabled(string root)
    {
        try
        {
            var info = new ShQueryRbInfo { cbSize = (uint)Marshal.SizeOf<ShQueryRbInfo>() };
            var hr = SHQueryRecycleBin(root, ref info);
            // S_OK = 0，S_FALSE = 1（查得到但空）都算可用；负数是失败。
            return hr >= 0;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>长路径前缀 <c>\\?\</c>。</summary>
    private const string LongPathPrefix = @"\\?\";

    /// <summary>UNC 长路径前缀 <c>\\?\UNC\</c>，网络路径的标志。</summary>
    private const string UncPrefix = @"\\?\UNC\";

    /// <summary>普通 UNC 前缀 <c>\\</c>。</summary>
    private const string NetworkPrefix = @"\\";

    /// <summary>把路径解析成真实路径（会穿透重解析点 / 共享目录映射）。</summary>
    private static string? ResolveFinalPath(string path)
    {
        const uint fileFlagBackupSemantics = 0x02000000;
        var handle = CreateFileW(path, 0, 0x00000007, IntPtr.Zero, 3, fileFlagBackupSemantics, IntPtr.Zero);
        if (handle == new IntPtr(-1))
        {
            return null;
        }

        try
        {
            var buffer = new StringBuilder(1024);
            var length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Capacity, 0);
            return length == 0 ? null : buffer.ToString();
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateFileW(string path, uint access, uint share,
        IntPtr security, uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(IntPtr handle, StringBuilder buffer,
        uint size, uint flags);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetVolumeNameForVolumeMountPoint(
        string volumeMountPoint, StringBuilder volumeName, uint bufferLength);

    /// <summary>SHQUERYRBINFO：SHQueryRecycleBin 的输出。</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct ShQueryRbInfo
    {
        public uint cbSize;
        public long i64Size;
        public long i64NumItems;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, EntryPoint = "SHQueryRecycleBinW")]
    private static extern int SHQueryRecycleBin(string rootPath, ref ShQueryRbInfo info);

    private static string SafeUserSid()
    {
        try
        {
            return WindowsIdentity.GetCurrent().User?.Value ?? string.Empty;
        }
        catch (Exception)
        {
            return string.Empty;
        }
    }

    #endregion

    #region 枚举

    private static List<DesktopEntry> EnumerateEntries()
    {
        var entries = new List<DesktopEntry>();
        AddFrom(UserDesktop, isPublic: false, entries);
        AddFrom(PublicDesktop, isPublic: true, entries);
        return entries;
    }

    /// <summary>
    /// 解析移动模式的目标目录：空 = 桌面下「临时文件」；相对路径 = 相对桌面；绝对路径 = 原样。
    /// </summary>
    public static string TrashFolderPath(ResetSettings settings)
    {
        var folder = settings.DesktopTrashFolder;
        if (string.IsNullOrWhiteSpace(folder))
        {
            folder = "临时文件";
        }

        return Path.IsPathRooted(folder) ? folder : Path.Combine(UserDesktop, folder);
    }

    /// <summary>
    /// 移动模式的目标文件夹如果在桌面上，它本身不能算「新增项」——
    /// 否则每收拾一次就把刚移进去的文件夹整个清掉，等于白移。
    /// </summary>
    private static string? TrashFolderNameOnDesktop()
    {
        try
        {
            var settings = ResetSettings.Current;
            if (settings.CleanMode != DesktopCleanMode.MoveToFolder)
            {
                return null;
            }

            var folder = settings.DesktopTrashFolder;
            if (string.IsNullOrWhiteSpace(folder))
            {
                return "临时文件";
            }

            // 绝对路径只有当它确实就在桌面根下时才需要排除。
            if (Path.IsPathRooted(folder))
            {
                var full = Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar);
                var desktop = UserDesktop.TrimEnd(Path.DirectorySeparatorChar);
                return full.StartsWith(desktop + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                    ? Path.GetFileName(full)
                    : null;
            }

            return Path.GetFileName(folder.TrimEnd(Path.DirectorySeparatorChar));
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static void AddFrom(string root, bool isPublic, List<DesktopEntry> into)
    {
        if (string.IsNullOrEmpty(root) || !Directory.Exists(root))
        {
            return;
        }

        // 只有用户桌面上那个移动目标需要排除；公共桌面不受影响。
        var excluded = isPublic ? null : TrashFolderNameOnDesktop();

        try
        {
            // 只取第一级，不递归——文件夹里面怎么变都不关心。
            foreach (var path in Directory.EnumerateFileSystemEntries(root))
            {
                var name = Path.GetFileName(path);
                if (string.IsNullOrEmpty(name) ||
                    string.Equals(name, "desktop.ini", StringComparison.OrdinalIgnoreCase) ||
                    // 插件自己生成的快捷方式不是「学生放的新东西」，不能被下一轮清理掉。
                    string.Equals(name, ExternalTriggerService.ShortcutFileName, StringComparison.OrdinalIgnoreCase) ||
                    (excluded is not null && string.Equals(name, excluded, StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                into.Add(new DesktopEntry(name, Directory.Exists(path), isPublic));
            }
        }
        catch (Exception)
        {
            // 读不了就跳过这个目录。注意调用方要能区分「空桌面」和「读不到」。
        }
    }

    #endregion
}
