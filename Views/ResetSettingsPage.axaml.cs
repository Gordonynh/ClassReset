using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Platform.Storage;
using ClassIsland.ClassReset.Interop;
using ClassIsland.ClassReset.Models;
using ClassIsland.ClassReset.Services;
using ClassIsland.Core.Abstractions.Controls;
using ClassIsland.Core.Attributes;
using ClassIsland.Shared;
using Microsoft.Extensions.DependencyInjection;

namespace ClassIsland.ClassReset.Views;

/// <summary>课后自动复原的设置页。</summary>
[SettingsPageInfo("gordon.classreset", "课后自动复原", "", "")]
public partial class ResetSettingsPage : SettingsPageBase, INotifyPropertyChanged
{
    private readonly ClassResetService? _service;

    public ResetSettings Settings => ResetSettings.Current;

    public ResetSettingsPage()
    {
        _service = IAppHost.Host?.Services.GetService<ClassResetService>();
        DataContext = this;
        InitializeComponent();

        if (_service is not null)
        {
            _service.StateChanged += (_, _) => Refresh();
        }

        // 设置里任何一项变了都把派生的显示文字重算一遍。
        // 不挂这个的话，拖完滑块旁边那个数字不会变——绑定的是本页的只读属性，
        // 而本页从来没为它发过变更通知。
        // 用 RefreshLight 而不是 Refresh：见 RefreshLight 的注释，
        // 全量重算会在拖滑块时反复枚举整个桌面。
        Settings.PropertyChanged += (_, _) => RefreshLight();
    }

    private void InitializeComponent()
    {
        AvaloniaXamlLoader.Load(this);
        WireEditors();
    }

    /// <summary>把六个点选编辑器接上数据。候选来自课表和现在开着的程序。</summary>
    private void WireEditors()
    {
        Editor("AcrossTimesEditor")?.Configure(
            () => Settings.ForceRunAcrossTimes.ToList(),
            list => { Settings.ForceRunAcrossTimes = list; Settings.Save(); RefreshLight(); },
            () => _service?.AllClassEndTimes ?? [],
            "自定义，如 13:00",
            NormalizeTime, "格式为 HH:mm");

        Editor("ShutdownTimesEditor")?.Configure(
            () => Settings.AutoShutdownTimes.ToList(),
            list => { Settings.AutoShutdownTimes = list; Settings.Save(); RefreshLight(); },
            () => _service?.AllClassEndTimes ?? [],
            "自定义，如 22:40",
            NormalizeTime, "格式为 HH:mm");

        Editor("InstantSubjectsEditor")?.Configure(
            () => Settings.InstantResetSubjects.ToList(),
            list => { Settings.InstantResetSubjects = list; Settings.Save(); },
            () => _service?.AllSubjectNames ?? []);

        Editor("NeverSubjectsEditor")?.Configure(
            () => Settings.NeverResetSubjects.ToList(),
            list => { Settings.NeverResetSubjects = list; Settings.Save(); },
            () => _service?.AllSubjectNames ?? []);

        Editor("KeywordsEditor")?.Configure(
            () => Settings.AlwaysTriggerKeywords.ToList(),
            list => { Settings.AlwaysTriggerKeywords = list; Settings.Save(); },
            RunningProcessNames,
            "自定义关键词");

        Editor("ProcessWhitelistEditor")?.Configure(
            () => Settings.ProcessWhitelist.ToList(),
            list => { Settings.ProcessWhitelist = list; Settings.Save(); RefreshLight(); },
            WhitelistSuggestions,
            "进程名:xxx / 标题:xxx / 路径:xxx，支持 * 通配",
            NormalizeWhitelist, "格式无法识别");

        Editor("UsbWhitelistEditor")?.Configure(
            () => Settings.UsbWhitelist.ToList(),
            list => { Settings.UsbWhitelist = list; Settings.Save(); RefreshLight(); },
            UsbSuggestions,
            "标签:xxx / 盘符:E / 序列号:xxx，支持 * 通配",
            NormalizeUsb, "格式无法识别");

        Editor("SubjectActionsEditor")?.Configure(
            () => Settings.SubjectActionRules.ToList(),
            list => { Settings.SubjectActionRules = list; Settings.Save(); RefreshLight(); },
            () => _service?.AllSubjectNames ?? [],
            "科目:关程序,弹U盘,清桌面,补图标,排位置",
            NormalizeSubjectActions, "格式无法识别，如 体育:弹U盘,排位置");

        Editor("NoResetBreaksEditor")?.Configure(
            () => Settings.NoResetBreaks.ToList(),
            list => { Settings.NoResetBreaks = list; Settings.Save(); RefreshLight(); },
            () => Enumerable.Range(1, 8).Select(x => $"{x}-{x + 1}").ToList(),
            "如 2-3：第 2 节与第 3 节之间不还原",
            NormalizeBreak, "格式无法识别，如 2-3");

        Editor("NoResetPeriodsEditor")?.Configure(
            () => Settings.NoResetPeriods.ToList(),
            list => { Settings.NoResetPeriods = list; Settings.Save(); RefreshLight(); },
            () => ["09:00-11:30 工作日 每天", "12:30-14:00 * 每周",
                   "18:00-20:00 周五 2026-12-01~2026-12-31 一次"],
            "时刻 周几 日期范围 频率；例：09:00-11:30 周一二三 每周",
            NormalizePeriod, "格式无法识别，如 09:00-11:30 工作日 每天");
    }

    /// <summary>U 盘白名单候选：当前插着的盘的标签和盘符。</summary>
    private static List<string> UsbSuggestions()
    {
        var result = new List<string>();
        try
        {
            foreach (var drive in UsbEjector.FindRemovableDrives())
            {
                var label = drive.VolumeLabel;
                if (!string.IsNullOrWhiteSpace(label))
                {
                    result.Add($"标签:{label}");
                }

                result.Add($"盘符:{drive.Name.TrimEnd(Path.DirectorySeparatorChar)}");
            }
        }
        catch (Exception)
        {
            // 枚举失败就留空，手动输入照样可用。
        }

        return result.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static string? NormalizeUsb(string text) => UsbWhitelistEntry.Parse(text)?.ToString();

    private static string? NormalizeSubjectActions(string text) => SubjectActionEntry.Parse(text)?.ToString();

    private static string? NormalizeBreak(string text) => BreakSkipEntry.Parse(text)?.ToString();

    private static string? NormalizePeriod(string text) => NoResetPeriodEntry.Parse(text)?.ToString();

    private ClassIsland.PluginShared.TokenListEditor? Editor(string name) =>
        this.FindControl<ClassIsland.PluginShared.TokenListEditor>(name);

    private static string? NormalizeTime(string text) =>
        ResetSettings.ParseTimePoint(text)?.ToString(@"hh\:mm");

    /// <summary>现在任务栏上开着的程序名，当关键词和白名单的候选。</summary>
    private static List<string> RunningProcessNames()
    {
        try
        {
            return WindowScanner.Enumerate()
                .Select(w => w.ProcessName)
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(x => x, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch (Exception)
        {
            return [];
        }
    }

    /// <summary>白名单候选项：当前开着的进程名，外加几个窗口标题。</summary>
    private static List<string> WhitelistSuggestions()
    {
        var result = new List<string>();
        var titles = 0;
        try
        {
            foreach (var w in WindowScanner.Enumerate())
            {
                if (!string.IsNullOrWhiteSpace(w.ProcessName))
                {
                    result.Add($"进程名:{w.ProcessName}");
                }

                // 标题太长会把整排选项撑开，截一下；按包含匹配，截过的片段照样能命中。
                if (titles < 5 && !string.IsNullOrWhiteSpace(w.Title))
                {
                    var title = w.Title.Length > 30 ? w.Title[..30] + "…" : w.Title;
                    result.Add($"标题:{title}");
                    titles++;
                }
            }
        }
        catch (Exception)
        {
            // 枚举失败就没有候选项，手动输入仍然可用。
        }

        return result.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static string? NormalizeWhitelist(string text) => ProcessWhitelistEntry.Parse(text)?.ToString();

    /// <summary>三种清理方式单选，界面上用 RadioButton 直接选。</summary>
    public bool UseMoveToFolder
    {
        get => Settings.CleanMode == DesktopCleanMode.MoveToFolder;
        set { if (value) SetCleanMode(DesktopCleanMode.MoveToFolder); }
    }

    public bool UseRecycleBin
    {
        get => Settings.CleanMode == DesktopCleanMode.RecycleBin;
        set { if (value) SetCleanMode(DesktopCleanMode.RecycleBin); }
    }

    public bool UseDirectDelete
    {
        get => Settings.CleanMode == DesktopCleanMode.DeletePermanently;
        set { if (value) SetCleanMode(DesktopCleanMode.DeletePermanently); }
    }

    private void SetCleanMode(DesktopCleanMode mode)
    {
        if (Settings.CleanMode == mode)
        {
            return;
        }

        Settings.CleanMode = mode;
        Settings.Save();
        RefreshLight();
        Raise(nameof(UseMoveToFolder), nameof(UseRecycleBin), nameof(UseDirectDelete));
    }

    private string CurrentCleanModeName => Settings.CleanMode switch
    {
        DesktopCleanMode.MoveToFolder => "移动到指定文件夹",
        DesktopCleanMode.DeletePermanently => "直接删除",
        _ => "回收站"
    };

    private string InactiveText => $"不生效（当前使用「{CurrentCleanModeName}」）。";

    #region 显示文字

    /// <summary>白名单当前内容，把格式问题当场说出来。</summary>
    public string WhitelistSummary
    {
        get
        {
            var rules = ProcessWhitelistEntry.ParseAll(Settings.ProcessWhitelist);
            var invalid = Settings.ProcessWhitelist.Count(x => ProcessWhitelistEntry.Parse(x) is null);
            var head = rules.Count == 0
                ? "当前为空：所有任务栏程序都会被关闭，也都可能触发复原。"
                : $"当前 {rules.Count} 条：{string.Join("、", rules.Select(x => x.ToString()))}";
            if (invalid > 0)
            {
                head += $"；另有 {invalid} 条格式不对已忽略";
            }

            return head + "\n命中的程序不关闭、也不计入触发判定。批注这类要一直开着的软件写进来即可。";
        }
    }

    /// <summary>现在有哪些「需要收拾」的情况。</summary>
    public string StatusText
    {
        get
        {
            if (_service is null)
            {
                return "插件未就绪。";
            }

            var reasons = _service.CollectReasons(Settings);
            var windows = WindowScanner.Enumerate();
            var whiteList = ProcessWhitelistEntry.ParseAll(Settings.ProcessWhitelist);
            var protectedCount = windows.Count(w => ProcessGuard.IsWhitelistedWindow(w, whiteList, out _));
            var head = reasons.Count == 0
                ? "当前无需重置。"
                : "将触发：" + string.Join("；", reasons);
            var subject = _service.CurrentPreviousSubject;
            var subjectText = string.IsNullOrEmpty(subject) ? string.Empty : $"　上一节：{subject}";
            return $"{head}\n任务栏窗口 {windows.Count} 个" +
                   (protectedCount > 0 ? $"（其中 {protectedCount} 个在白名单里，不关不触发）" : string.Empty) +
                   $"。{subjectText}";
        }
    }

    public string BaselineText
    {
        get
        {
            if (_service is null)
            {
                return string.Empty;
            }

            var desktop = _service.Desktop;
            if (!desktop.HasBaseline)
            {
                return $"未录入。桌面位置:{DesktopLayoutService.UserDesktop}\n" +
                       "未录入基线时不执行任何桌面操作。";
            }

            var s = desktop.Snapshot;
            var line = $"已录入 {s.CapturedAt:MM-dd HH:mm}：{s.Entries.Count} 个项目" +
                       (s.HasIconPositions ? $"、{s.IconPositions.Count} 个图标位置" : "（未读到图标位置）");
            var diff = desktop.Compare();
            var backup = desktop.BackupCount;
            var backupText = backup == 0
                ? $"\n备份：0 项（{desktop.BackupFolder}），缺失时无法补齐"
                : $"\n备份：{backup} 项（{desktop.BackupFolder}）";
            return $"{line}\n当前：{diff.Summary}{backupText}";
        }
    }

    public string HistoryText
    {
        get
        {
            if (_service is null || _service.History.Count == 0)
            {
                return "暂无记录。";
            }

            return string.Join("\n", _service.History.Take(6).Select(x => x.ToString()));
        }
    }

    public string GraceText => $"{Settings.GraceMilliseconds / 1000.0:F1} 秒";

    public string RetryDelayText
    {
        get
        {
            var s = Settings.RetryDelaySeconds;
            return s < 60 ? $"{s} 秒" : $"{s / 60.0:0.#} 分钟";
        }
    }

    /// <summary>移动模式的说明，把实际目标路径说清楚。</summary>
    public string MoveFolderWarning
    {
        get
        {
            if (Settings.CleanMode != DesktopCleanMode.MoveToFolder)
            {
                return InactiveText + "把多余文件移到一个文件夹，随时能翻回来。适合 C 盘回收站不可靠的环境。";
            }

            var folder = DesktopLayoutService.TrashFolderPath(Settings);
            return $"当前使用：{folder}\n重名自动加序号，不覆盖已有文件。";
        }
    }

    /// <summary>直接删除那一项的说明。选中时必须把「找不回来」说在明面上。</summary>
    public string DirectDeleteWarning => Settings.CleanMode != DesktopCleanMode.DeletePermanently
        ? InactiveText + "选中后新增文件会被永久删除，不进回收站，无法找回。"
        : "⚠ 已选中：桌面上新增的文件会被永久删除，不进回收站，无法找回。";

    public string CellSizeText => $"{Settings.OverlayCellSize:F0} px";

    /// <summary>
    /// 按当前屏幕算出每帧要画多少个格子，让「调大一点」的收益是看得见的。
    /// </summary>
    /// <remarks>
    /// 开销和格子数成正比，格子数是 <c>宽 × 高 ÷ 边长²</c>——边长翻倍，开销降到四分之一。
    /// 只影响铺满整屏的复原动画；提醒条上那个还是听 UltraCode 设置页的。
    /// </remarks>
    public string CellSizeSummary
    {
        get
        {
            var cell = Math.Clamp(Settings.OverlayCellSize, 3, 40);
            var screen = TopLevel.GetTopLevel(this)?.Screens?.Primary?.Bounds;
            var width = screen?.Width ?? 1920;
            var height = screen?.Height ?? 1080;
            var cells = (long)Math.Ceiling(width / cell) * (long)Math.Ceiling(height / cell);

            _ = cells;
            _ = width;
            _ = height;
            return "仅影响全屏的重置动画。调大可降低性能占用，颗粒更粗。";
        }
    }

    /// <summary>
    /// 回收站可不可用。
    /// </summary>
    /// <remarks>
    /// 走的是和执行时同一套判断（解析真实路径），不是看盘符类型——
    /// 指向网络位置的重解析点，盘符类型照样报 <c>Fixed</c>，看它会得到相反的结论。
    /// </remarks>
    public string RecycleWarning
    {
        get
        {
            if (Settings.CleanMode != DesktopCleanMode.RecycleBin)
            {
                return InactiveText + "新增文件移入回收站，可随时找回。";
            }

            var desktop = DesktopLayoutService.UserDesktop;
            if (!DesktopLayoutService.CanRecycleOnDesktop)
            {
                return $"⚠ 已选中，但桌面（{desktop}）可能不支持回收站。届时会如实上报而不删除，" +
                       "可改选「移动到指定文件夹」或「直接删除」。";
            }

            return "当前使用：新增文件移入回收站，可随时找回。过大的文件自动跳过。";
        }
    }

    #endregion

    #region 逗号分隔的列表

    /// <summary>把用户填的时刻回读一遍，认出来几个就说几个——写错了要能当场看见。</summary>
    public string AcrossTimesSummary => DescribePoints(Settings.ForceRunAcrossTimes,
        Settings.ForceRunAcrossPoints, "若跨越此时间点（如午休等），忽略连堂判定。");

    public string ShutdownTimesSummary => DescribePoints(Settings.AutoShutdownTimes,
        Settings.AutoShutdownPoints, "先进行重置后关机。");

    private static string DescribePoints(List<string> raw, List<TimeSpan> parsed, string hint)
    {
        if (raw.Count == 0)
        {
            return hint + "　当前未设置。";
        }

        var text = string.Join("、", parsed.Select(x => x.ToString(@"hh\:mm")));
        var bad = raw.Count - parsed.Count;
        return bad == 0
            ? $"{hint}　当前:{text}"
            : $"{hint}　当前:{text}；另有 {bad} 个无法识别，格式为 HH:mm";
    }

    #endregion

    /// <summary>
    /// 只重算便宜的显示文字。改设置（拖滑块）走这条。
    /// </summary>
    /// <remarks>
    /// <b>这里绝对不能带上 <see cref="StatusText"/> 和 <see cref="BaselineText"/>。</b>
    /// 那两个会枚举任务栏窗口、枚举整个桌面目录、还会走 Shell COM 读图标位置；
    /// 而桌面可能是个装了几十万个文件的共享目录。拖一下滑块就是几十次重算，
    /// 界面会直接卡死。
    /// <para/>
    /// 也不能带上那些 TextBox 绑的属性（<c>AcrossTimesText</c> 之类）——
    /// 重新通知会把输入框里的文字换成规范化之后的版本，正在打字的人会被打断。
    /// </remarks>
    private void RefreshLight()
    {
        Raise(nameof(GraceText), nameof(CellSizeText), nameof(CellSizeSummary),
            nameof(RetryDelayText), nameof(DirectDeleteWarning), nameof(RecycleWarning),
            nameof(MoveFolderWarning), nameof(UseMoveToFolder), nameof(UseRecycleBin),
            nameof(UseDirectDelete), nameof(AcrossTimesSummary), nameof(ShutdownTimesSummary),
            nameof(WhitelistSummary), nameof(HistoryText), nameof(UriTriggerSummary), nameof(UriListText),
            nameof(UsbWhitelistSummary), nameof(SubjectActionsSummary), nameof(QuietSummary),
            nameof(NoResetBreaksSummary), nameof(NoResetPeriodsSummary),
            nameof(LocalTriggerSummary), nameof(LocalUrlText));
    }

    /// <summary>全部重算，包括要枚举窗口和桌面的那几项。只在按「刷新」和状态真的变了时调。</summary>
    private void Refresh()
    {
        RefreshLight();
        Raise(nameof(StatusText), nameof(BaselineText), nameof(RecycleWarning), nameof(BackupHistoryText));
    }

    private void Raise(params string[] names)
    {
        foreach (var name in names)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        }
    }

    private void OnRefresh(object? sender, RoutedEventArgs e) => Refresh();

    private void OnPreview(object? sender, RoutedEventArgs e) => _service?.Preview();

    private void OnRunNow(object? sender, RoutedEventArgs e) => _service?.RunNow();

    private void OnPreviewShutdown(object? sender, RoutedEventArgs e) => _service?.PreviewShutdown();

    private void OnCapture(object? sender, RoutedEventArgs e)
    {
        _service?.CaptureBaseline();
        Refresh();
    }

    /// <summary>链接触发的当前状态，把「关掉了」这件事说在明面上。</summary>
    public string UriTriggerSummary =>
        Settings.EnableUriTrigger
            ? "已开启：classisland://plugins/classreset/... 形式的链接可以触发复原。"
            : "已关闭：所有外部链接和桌面快捷方式一律不响应。";

    /// <summary>四个可用链接，带上当前令牌，直接可复制。</summary>
    public string UriListText
    {
        get
        {
            var token = Settings.UriTriggerToken;
            return string.Join("\n", ExternalTriggerService.Commands
                .Select(x => $"{x.Name}：{ExternalTriggerService.BuildUri(x.Command, token)}\n　{x.Description}"));
        }
    }

    /// <summary>本机 HTTP 触发的当前状态。</summary>
    public string LocalTriggerSummary =>
        Settings.EnableLocalHttpTrigger
            ? $"监听 127.0.0.1:{Settings.LocalHttpPort}，只对这台电脑开放；令牌与上面的链接共用。"
            : "已关闭：127.0.0.1 链接一律不响应。";

    /// <summary>本机链接，带上当前令牌，直接可复制。</summary>
    public string LocalUrlText
    {
        get
        {
            var token = Settings.UriTriggerToken;
            return string.Join("\n", ExternalTriggerService.Commands
                .Select(x => $"{x.Name}：{ExternalTriggerService.BuildLocalUrl(x.Command, Settings.LocalHttpPort, token)}"));
        }
    }

    private async void OnCopyUri(object? sender, RoutedEventArgs e)
    {
        var uri = ExternalTriggerService.BuildUri("run", Settings.UriTriggerToken);
        if (TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard)
        {
            await clipboard.SetTextAsync(uri);
        }
    }

    private async void OnCopyLocalUri(object? sender, RoutedEventArgs e)
    {
        var uri = ExternalTriggerService.BuildLocalUrl("run", Settings.LocalHttpPort, Settings.UriTriggerToken);
        if (TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard)
        {
            await clipboard.SetTextAsync(uri);
        }
    }

    private void OnLocalPortChanged(object? sender, RoutedEventArgs e)
    {
        if (sender is TextBox box && int.TryParse(box.Text, out var port) && port is > 0 and <= 65535)
        {
            Settings.LocalHttpPort = port;
        }
        _service?.RestartLocalTrigger();
        Refresh();
    }

    private void OnCreateShortcut(object? sender, RoutedEventArgs e)
    {
        var path = ExternalTriggerService.CreateDesktopShortcut(out var error);
        if (path is not null)
        {
            _service?.RecordExternal($"已在桌面创建快捷方式：{path}");
            Refresh();
        }
        else
        {
            _service?.RecordExternal($"创建桌面快捷方式失败：{error}");
        }
    }

    /// <summary>U 盘白名单当前内容。</summary>
    public string UsbWhitelistSummary
    {
        get
        {
            var rules = UsbWhitelistEntry.ParseAll(Settings.UsbWhitelist);
            var invalid = Settings.UsbWhitelist.Count(x => UsbWhitelistEntry.Parse(x) is null);
            var head = rules.Count == 0
                ? "当前为空：所有可移动磁盘都会被弹出。"
                : $"当前 {rules.Count} 条：{string.Join("、", rules.Select(x => x.ToString()))}";
            if (invalid > 0)
            {
                head += $"；另有 {invalid} 条格式不对已忽略";
            }

            return head + "\n命中的盘既不弹出，也不计入「有 U 盘没弹出」的触发判定。";
        }
    }

    /// <summary>按科目定制的当前规则。</summary>
    public string SubjectActionsSummary
    {
        get
        {
            var rules = SubjectActionEntry.ParseAll(Settings.SubjectActionRules);
            var invalid = Settings.SubjectActionRules.Count(x => SubjectActionEntry.Parse(x) is null);
            var head = rules.Count == 0
                ? "当前为空：所有科目都按上面的全局开关执行。"
                : $"当前 {rules.Count} 条：{string.Join("；", rules.Select(x => x.ToString()))}";
            if (invalid > 0)
            {
                head += $"；另有 {invalid} 条格式不对已忽略";
            }

            return head + "\n只做规则里列的步骤，没列的跳过；没写规则的科目按全局开关走。";
        }
    }

    /// <summary>不还原的课间。</summary>
    public string NoResetBreaksSummary
    {
        get
        {
            var rules = BreakSkipEntry.ParseAll(Settings.NoResetBreaks);
            var invalid = Settings.NoResetBreaks.Count(x => BreakSkipEntry.Parse(x) is null);
            var head = rules.Count == 0
                ? "当前为空：每个课间都会按上面的条件判断是否自动复原。"
                : $"当前 {rules.Count} 条：{string.Join("、", rules.Select(x => x.ToString()))}";
            if (invalid > 0)
            {
                head += $"；另有 {invalid} 条格式不对已忽略";
            }
            return head + "\n序号按课表里的正课从 1 开始。手动执行不受影响。";
        }
    }

    /// <summary>不还原时间段的当前规则与生效状态。</summary>
    public string NoResetPeriodsSummary
    {
        get
        {
            var rules = NoResetPeriodEntry.ParseAll(Settings.NoResetPeriods);
            var invalid = Settings.NoResetPeriods.Count(x => NoResetPeriodEntry.Parse(x) is null);
            var used = new HashSet<string>(Settings.HandledPeriods);
            var active = rules.Where(x => x.IsActive(DateTime.Now, used)).ToList();
            var head = rules.Count == 0
                ? "当前为空：不按时间段免还原。"
                : $"当前 {rules.Count} 条：{string.Join("；", rules.Select(x => x.ToString()))}";
            if (invalid > 0)
            {
                head += $"；另有 {invalid} 条格式不对已忽略";
            }
            if (active.Count > 0)
            {
                head += "\n现在正在生效，自动复原已暂停。";
            }
            return head + "\n时间段只拦自动复原；手动执行仍可用。";
        }
    }

    /// <summary>免打扰现在的实际状态。</summary>
    public string QuietSummary
    {
        get
        {
            if (!Settings.QuietModeEnabled)
            {
                return "关闭：下课和定时关机照常触发。手动执行不受此项影响。";
            }

            return ClassResetService.IsQuietNow(Settings)
                ? $"生效中：自动复原与定时关机已暂停，直到 {Settings.QuietUntil} 或手动关闭。"
                : "已过免打扰时刻或已手动结束，自动流程恢复正常。";
        }
    }

    /// <summary>桌面备份历史状态。</summary>
    public string BackupHistoryText
    {
        get
        {
            if (_service is null)
            {
                return "插件未就绪。";
            }

            var current = _service.Desktop.BackupCount;
            var history = _service.Desktop.HistoryCount;
            return $"当前备份 {current} 项，历史 {history} 份" +
                   (Settings.BackupKeepCount == 0 ? "（保留 0 份 = 不存历史）" : $"，最多保留 {Settings.BackupKeepCount} 份") +
                   $"。目录：{_service.Desktop.BackupFolder}";
        }
    }

    private void OnCleanBackups(object? sender, RoutedEventArgs e)
    {
        if (_service is null)
        {
            return;
        }

        var removed = _service.Desktop.PruneHistory();
        _service.RecordExternal($"清理旧备份：删除 {removed} 份");
        Refresh();
    }

    private async void OnExportLog(object? sender, RoutedEventArgs e)
    {
        var path = await PickSave("课后复原-执行记录.txt");
        if (path is null)
        {
            return;
        }

        var error = ClassResetService.ExportHistory(path, _service?.History ?? []);
        _service?.RecordExternal(error is null ? $"已导出执行记录：{path}" : $"导出执行记录失败：{error}");
        Refresh();
    }

    private async void OnExportSettings(object? sender, RoutedEventArgs e)
    {
        var path = await PickSave("课后复原-设置.json");
        if (path is null)
        {
            return;
        }

        var error = ResetSettings.ExportTo(path);
        _service?.RecordExternal(error is null ? $"已导出设置：{path}" : $"导出设置失败：{error}");
    }

    private async void OnImportSettings(object? sender, RoutedEventArgs e)
    {
        var top = TopLevel.GetTopLevel(this);
        if (top?.StorageProvider is not { CanOpen: true } storage)
        {
            _service?.RecordExternal("导入设置失败：当前环境不支持选择文件");
            return;
        }

        IReadOnlyList<IStorageFile> files;
        try
        {
            files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "导入课后复原设置",
                AllowMultiple = false
            });
        }
        catch (Exception ex)
        {
            _service?.RecordExternal($"导入设置失败：{ex.Message}");
            return;
        }

        if (files.Count == 0 || files[0].TryGetLocalPath() is not { } path)
        {
            return;
        }

        var error = ResetSettings.ImportFrom(path);
        if (error is null)
        {
            _service?.RecordExternal($"已导入设置：{path}");
            Refresh();
        }
        else
        {
            _service?.RecordExternal($"导入设置失败：{error}");
        }
    }

    private async Task<string?> PickSave(string suggested)
    {
        var top = TopLevel.GetTopLevel(this);
        if (top?.StorageProvider is not { CanSave: true } storage)
        {
            _service?.RecordExternal("导出失败：当前环境不支持保存文件");
            return null;
        }

        try
        {
            var file = await storage.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "选择保存位置",
                SuggestedFileName = suggested,
                FileTypeChoices = [FilePickerFileTypes.All]
            });
            return file?.TryGetLocalPath();
        }
        catch (Exception ex)
        {
            _service?.RecordExternal($"导出失败：{ex.Message}");
            return null;
        }
    }

    public new event PropertyChangedEventHandler? PropertyChanged;
}
