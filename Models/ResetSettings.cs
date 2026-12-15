using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using CommunityToolkit.Mvvm.ComponentModel;

namespace ClassIsland.ClassReset.Models;

/// <summary>
/// 桌面上新增项目怎么处理。三选一，按这个顺序展示。
/// </summary>
public enum DesktopCleanMode
{
    /// <summary>移到一个指定文件夹，随时能翻回来。</summary>
    MoveToFolder,

    /// <summary>移到回收站。</summary>
    RecycleBin,

    /// <summary>永久删除，找不回来。</summary>
    DeletePermanently
}

/// <summary>
/// 课后自动复原的设置。
/// </summary>
public partial class ResetSettings : ObservableObject
{
    public static ResetSettings Current { get; private set; } = new();

    private static string? _configPath;

    #region 触发

    /// <summary>总开关。</summary>
    [ObservableProperty] private bool _isEnabled = true;

    /// <summary>下课后等多少秒开始检查。</summary>
    [ObservableProperty] private int _delaySecondsAfterClass = 15;

    /// <summary>倒计时秒数。这段时间里点一下屏幕就取消。</summary>
    [ObservableProperty] private int _countdownSeconds = 5;

    /// <summary>
    /// 下一节课和上一节课是同一科目时跳过。
    /// </summary>
    /// <remarks>
    /// 连堂课中间不用收拾——老师还是同一个，东西还要接着用。
    /// </remarks>
    [ObservableProperty] private bool _skipWhenSameSubject = true;

    /// <summary>
    /// 即使同科目，只要两节课之间跨过了这些时刻中的<b>任意一个</b>，也照常执行。
    /// </summary>
    /// <remarks>
    /// 默认 09:40 / 13:00 / 18:00，正好卡在课表的三段长休里：
    /// 大课间 09:30–10:00、午休 12:30–14:30、晚饭 17:50–18:30。
    /// 跨过这么长的间隔说明教室很可能被别人用过，连堂的理由就不成立了。
    /// </remarks>
    [ObservableProperty] private List<string> _forceRunAcrossTimes = ["09:40", "13:00", "18:00"];

    /// <summary>
    /// 旧版本的单个时刻设置。
    /// </summary>
    /// <remarks>
    /// 只为读旧配置而留。<see cref="Initialize"/> 会把它迁移进
    /// <see cref="ForceRunAcrossTimes"/>，之后不再使用。
    /// </remarks>
    [ObservableProperty] private string? _forceRunAcrossTime;

    /// <summary>
    /// 这些科目下课后<b>直接开始重置</b>，不走倒计时。
    /// </summary>
    /// <remarks>
    /// 按<b>刚下课的那一节</b>的科目名判断。比如体育课下课后教室最乱，
    /// 又没人守着电脑，等倒计时没有意义。
    /// </remarks>
    [ObservableProperty] private List<string> _instantResetSubjects = [];

    /// <summary>
    /// 这些科目下课后<b>一律不重置</b>。同样按刚下课的那一节判断。
    /// </summary>
    [ObservableProperty] private List<string> _neverResetSubjects = [];

    /// <summary>
    /// 按科目定制复原动作。格式见 <see cref="SubjectActionEntry"/>。
    /// </summary>
    /// <remarks>
    /// 例：<c>体育:弹U盘,排位置</c> 表示体育课下课只弹 U 盘和摆图标，
    /// 不关程序也不清桌面；没写规则的科目按全局开关走。
    /// </remarks>
    [ObservableProperty] private List<string> _subjectActionRules = [];

    /// <summary>
    /// 哪两节课之间不自动还原。格式见 <see cref="BreakSkipEntry"/>。
    /// </summary>
    [ObservableProperty] private List<string> _noResetBreaks = [];

    /// <summary>
    /// 已经自动还原过的那个课间。重启插件后也不会在同一个课间再弹一次。
    /// </summary>
    [ObservableProperty] private string _handledBreakKey = "";

    #endregion

    #region 外部触发（URL / 自动化）

    /// <summary>
    /// 允许通过 <c>classisland://plugins/classreset/...</c> 链接触发复原。
    /// </summary>
    /// <remarks>
    /// 走的是和手动执行完全一样的路径：照弹倒计时、随时能点掉、受白名单和基线身份绑定约束。
    /// 关掉之后所有外部链接一律不响应——教室里不希望别人用一个链接就能让电脑动手时关掉它。
    /// </remarks>
    [ObservableProperty] private bool _enableUriTrigger = true;

    /// <summary>
    /// URL 触发的可选令牌。留空表示不校验；填了之后链接必须带上匹配的 token 参数。
    /// </summary>
    /// <remarks>
    /// 令牌只是防止误触和随手乱点，不是安全边界——本机进程总能读到配置文件。
    /// 真正拦住误删的是基线的身份绑定和数量、体积熔断。
    /// </remarks>
    [ObservableProperty] private string _uriTriggerToken = "";

    /// <summary>
    /// 允许通过本机回环地址的 HTTP 链接触发，例如 <c>http://127.0.0.1:18273/run</c>。
    /// </summary>
    /// <remarks>
    /// 服务只监听 127.0.0.1，不对局域网开放；链接令牌和 classisland: 链接共用同一个。
    /// </remarks>
    [ObservableProperty] private bool _enableLocalHttpTrigger = true;

    /// <summary>本机触发服务监听的端口。</summary>
    [ObservableProperty] private int _localHttpPort = 18273;

    #endregion

    #region 考试 / 免打扰

    /// <summary>免打扰模式。开启后到指定时刻之前，自动复原和定时关机都不打扰。</summary>
    /// <remarks>
    /// 用于考试、家长会之类「这段时间电脑必须保持原样」的场合。
    /// 手动执行（设置页按钮、URL、自动化行动）不受影响——那是人明确按下的。
    /// </remarks>
    [ObservableProperty] private bool _quietModeEnabled;

    /// <summary>免打扰到什么时候（<c>HH:mm</c>）。留空表示需要手动关闭。</summary>
    [ObservableProperty] private string _quietUntil = "";

    /// <summary>免打扰时刻的日期。跨零点时据此判断「已经到明天了」。</summary>
    [ObservableProperty] private DateTime _quietUntilDate = DateTime.MinValue;

    /// <summary>
    /// 按时间段免还原。可指定周几、生效日期范围、重复频率，格式见 <see cref="NoResetPeriodEntry"/>。
    /// </summary>
    [ObservableProperty] private List<string> _noResetPeriods = [];

    /// <summary>已经用掉的「一次」型免还原规则，导入配置时不带走。</summary>
    [ObservableProperty] private List<string> _handledPeriods = [];

    #endregion

    #region 定时关机

    /// <summary>到点自动关机。</summary>
    [ObservableProperty] private bool _autoShutdownEnabled = true;

    /// <summary>
    /// 在这些时刻关机。
    /// </summary>
    /// <remarks>
    /// 默认 12:30 / 22:40，正是课表里上午最后一节和晚上最后一节的下课点。
    /// 到点会先跑一遍复原流程，收拾完再弹关机倒计时。
    /// </remarks>
    [ObservableProperty] private List<string> _autoShutdownTimes = ["12:30", "22:40"];

    /// <summary>关机前的倒计时秒数。这段时间里点屏幕任意位置或按任意键即取消。</summary>
    [ObservableProperty] private int _shutdownCountdownSeconds = 30;

    /// <summary>
    /// 被取消之后过一会儿再来一次。
    /// </summary>
    /// <remarks>
    /// 取消往往不是「不要执行」，而是「现在不方便」——正讲着课、正播着视频。
    /// 隔几分钟重新问一次，比一次被取消就整轮作废合理。
    /// 重试前会重新判定一次条件：桌面已经收拾干净了就不再打扰。
    /// </remarks>
    [ObservableProperty] private bool _retryAfterCancel = true;

    /// <summary>取消后隔多少秒重试。</summary>
    [ObservableProperty] private int _retryDelaySeconds = 180;

    /// <summary>
    /// 最多重试几次。
    /// </summary>
    /// <remarks>不设上限就成了没完没了的骚扰，到次数还没通过就这一轮作罢。</remarks>
    [ObservableProperty] private int _maxRetries = 2;

    /// <summary>
    /// 关机前先强制退出任务栏上的软件。
    /// </summary>
    /// <remarks>
    /// 不这么做的话，只要有一个程序弹着「是否保存」，Windows 的关机就会停在那儿等，
    /// 教室里没人管，第二天来还开着。先自己把它们清干净，关机才是确定会发生的事。
    /// <para/>
    /// 受保护的进程（系统外壳、输入法、远程控制、ClassIsland 自己）照样不碰。
    /// </remarks>
    [ObservableProperty] private bool _killAppsBeforeShutdown = true;

    #endregion

    #region 判定条件（满足任意一条就提示复原）

    /// <summary>有任务栏窗口开着就算需要收拾。</summary>
    [ObservableProperty] private bool _triggerOnOpenWindows = true;

    /// <summary>桌面布局变了就算需要收拾。</summary>
    [ObservableProperty] private bool _triggerOnDesktopChanged = true;

    /// <summary>有可移动磁盘没弹出就算需要收拾。</summary>
    [ObservableProperty] private bool _triggerOnRemovableDrive = true;

    /// <summary>
    /// 只要窗口标题或进程名里含有这些关键词就一定算「需要收拾」，
    /// 即使别的条件都不满足。
    /// </summary>
    /// <remarks>
    /// 默认带上 <c>Hite</c>（鸿合）、<c>WPS</c> 和 <c>Seewo</c>（希沃）——
    /// 这几类最常被学生留在屏幕上。大小写不敏感。
    /// </remarks>
    [ObservableProperty] private List<string> _alwaysTriggerKeywords = ["Hite", "WPS", "Seewo"];

    #endregion

    #region 复原动作（各自可关）

    /// <summary>关闭任务栏上的软件。</summary>
    [ObservableProperty] private bool _closeTaskbarApps = true;

    /// <summary>温和关闭失败后强制结束进程。</summary>
    [ObservableProperty] private bool _forceKillIfNotClosed = true;

    /// <summary>温和关闭之后等多少毫秒再强杀。</summary>
    [ObservableProperty] private int _graceMilliseconds = 1500;

    /// <summary>弹出可移动磁盘。</summary>
    [ObservableProperty] private bool _ejectRemovableDrives = true;

    /// <summary>
    /// U 盘白名单：命中的盘不弹出。格式见 <see cref="UsbWhitelistEntry"/>。
    /// </summary>
    /// <remarks>
    /// 老师的备课 U 盘插着不拿走时，一节课下课就被弹掉很烦人。
    /// 按卷标、盘符或卷序列号匹配，支持通配。
    /// </remarks>
    [ObservableProperty] private List<string> _usbWhitelist = [];

    /// <summary>把桌面上新增的文件移到回收站。</summary>
    [ObservableProperty] private bool _recycleNewDesktopItems = true;

    /// <summary>
    /// 新增的<b>文件夹</b>也移到回收站。
    /// </summary>
    /// <remarks>
    /// 单独一个开关，因为文件夹的体量不可预知。真删之前还会递归统计一遍，
    /// 超过 <c>MaxFolderFiles</c> 个文件或 <c>MaxFolderBytes</c> 就跳过并如实上报。
    /// </remarks>
    [ObservableProperty] private bool _recycleNewDesktopFolders = true;

    /// <summary>
    /// 一次最多清理多少个新增项，超过就只上报不删除。
    /// </summary>
    /// <remarks>
    /// 这是防「基线出问题导致误删一整个桌面」的熔断。
    /// <para/>
    /// <b>老版本这里算错过。</b>原来的上限是
    /// <c>Math.Min(10, Math.Max(1, 基线项目数 / 4))</c>——基线有 11 项时上限只有 <b>2</b>，
    /// 学生多放 3 个东西就整批不删了，表现就是「桌面清理从来没生效过」。
    /// 现在改成直接给一个绝对值，和基线大小无关。
    /// </remarks>
    [ObservableProperty] private int _maxRecycleItems = 25;

    /// <summary>
    /// 桌面上新增项目怎么处理，三选一。
    /// </summary>
    /// <remarks>
    /// 顺序是「移动 &gt; 回收站 &gt; 直接删除」，默认回收站。选中的那一项生效，
    /// 另外两项一律不生效——不再靠多个开关互相覆盖来定优先级。
    /// <para/>
    /// 回收站失败也不会偷偷降级成永久删除：要永久删除就得明确选第三项。
    /// 真正拦住误删的是基线的身份绑定（机器名 + 用户 SID + 桌面路径）和数量、体积熔断。
    /// </remarks>
    [ObservableProperty] private DesktopCleanMode _cleanMode = DesktopCleanMode.RecycleBin;

    /// <summary>旧版本的「移动到指定文件夹」开关，只为读旧配置而留。</summary>
    [JsonPropertyName("MoveToDesktopFolder")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? LegacyMoveToDesktopFolder { get; set; }

    /// <summary>旧版本的「直接删除」开关，只为读旧配置而留。</summary>
    [JsonPropertyName("DeleteWithoutRecycleBin")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? LegacyDeleteWithoutRecycleBin { get; set; }

    /// <summary>
    /// 移动模式的目标文件夹。
    /// </summary>
    /// <remarks>
    /// 留空表示桌面下的「临时文件」；相对路径按桌面解析；写绝对路径就用绝对路径。
    /// 目标不存在时会自动创建，重名时自动加序号后缀，绝不覆盖已有文件。
    /// </remarks>
    [ObservableProperty] private string _desktopTrashFolder = "临时文件";

    /// <summary>恢复桌面图标位置。</summary>
    [ObservableProperty] private bool _restoreIconPositions = true;

    /// <summary>
    /// 基线里有、现在被删掉的桌面项目，从录入基线时的备份里补齐。
    /// </summary>
    /// <remarks>
    /// 备份只在这里用：录基线时把桌面第一级项目复制进插件目录的
    /// <c>桌面备份</c> 文件夹，还原时只补比对判为缺失的那几项，
    /// 且目标已存在时一律跳过、绝不覆盖。
    /// 没录过基线或备份目录不存在时什么都不做。
    /// </remarks>
    [ObservableProperty] private bool _restoreMissingDesktopItems = true;

    /// <summary>桌面备份历史保留几份。0 表示只留当前一份。</summary>
    [ObservableProperty] private int _backupKeepCount = 5;

    /// <summary>
    /// 复原遮罩上像素场的格子边长。
    /// </summary>
    /// <remarks>
    /// 只影响铺满整屏的复原动画，不影响提醒条上的那个（那个听 UltraCode 设置页的）。
    /// <para/>
    /// 每帧开销和格子数成正比，而格子数是 <c>宽 × 高 ÷ 边长²</c>——<b>边长翻倍，开销降到四分之一</b>。
    /// 提醒条只有几百像素宽，边长 6 无所谓；整屏完全是另一回事：
    /// 4K 屏在边长 6 时每帧要算 23 万个格子。默认 10，教室那种老机器可以再往上调。
    /// </remarks>
    [ObservableProperty] private double _overlayCellSize = 10;

    /// <summary>
    /// 在多屏环境下，每个屏幕都盖一层遮罩。
    /// </summary>
    /// <remarks>
    /// 教室双屏时只盖主屏的话，学生还能在副屏上操作。
    /// 默认开；老机器嫌像素场开销大可以关掉，只盖主屏。
    /// </remarks>
    [ObservableProperty] private bool _overlayAllScreens = true;

    /// <summary>
    /// 用户自定义进程白名单。命中的程序不关闭、也不计入「需要收拾」的触发判定。
    /// </summary>
    /// <remarks>
    /// 每行一条规则，支持三种写法：
    /// <list type="bullet">
    /// <item><c>进程名:xxx</c>（可省略前缀；带 .exe 会自动去掉）</item>
    /// <item><c>标题:xxx</c> —— 按窗口标题包含匹配</item>
    /// <item><c>路径:xxx</c> —— 按可执行文件完整路径包含匹配</item>
    /// </list>
    /// 值里可以用 <c>*</c> 通配。适合批注、网课、远控这类必须一直开着的软件：
    /// 光是不关闭还不够——它们开着本身就会触发复原倒计时，所以这里一并从触发判定里排除。
    /// <para/>
    /// 真正的硬保护写在 <see cref="Services.ProcessGuard"/> 里，用户改不动——
    /// explorer、系统进程、ClassIsland 自己那些，任何情况下都不许碰。
    /// </remarks>
    [ObservableProperty] private List<string> _processWhitelist =
        ["ToDesk", "SunloginClient", "TeamViewer", "BingWallpaper"];

    /// <summary>旧版本的白名单字段，只为读旧配置而留。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [ObservableProperty] private List<string>? _neverCloseProcesses;

    #endregion

    #region 读写

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public static void Initialize(string pluginConfigFolder)
    {
        _configPath = Path.Combine(pluginConfigFolder, "settings.json");
        try
        {
            if (File.Exists(_configPath) &&
                JsonSerializer.Deserialize<ResetSettings>(File.ReadAllText(_configPath), JsonOptions) is { } loaded)
            {
                Current = loaded;
            }
        }
        catch (Exception)
        {
            // 配置坏了就用默认值，不要因为一个 json 拦住整个插件。
        }

        Current.MigrateLegacyAcrossTime();
        Current.MigrateLegacyWhitelist();
        Current.MigrateLegacyCleanMode();
        Current.PropertyChanged += (_, _) => Current.Save();
    }

    public void Save()
    {
        if (_configPath is null)
        {
            return;
        }

        try
        {
            var dir = Path.GetDirectoryName(_configPath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            File.WriteAllText(_configPath, Serialize());
        }
        catch (Exception)
        {
            // 存不上就算了，下次再存。
        }
    }

    private string Serialize() => JsonSerializer.Serialize(this, JsonOptions);

    /// <summary>把当前设置导出到指定文件。返回失败原因，成功返回 null。</summary>
    /// <remarks>
    /// 导出的只是设置项，不包含桌面基线——基线绑机器（机器名 + SID + 桌面路径），
    /// 拷到别的电脑上也用不了，而且里面可能有学生文件的备份。
    /// </remarks>
    public static string? ExportTo(string path)
    {
        try
        {
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            File.WriteAllText(path, Current.Serialize());
            return null;
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
    }

    /// <summary>从文件导入设置。返回失败原因，成功返回 null。</summary>
    /// <remarks>
    /// 先反序列化成临时对象再校验，成功了才整体替换 <see cref="Current"/>——
    /// 半截坏配置比没有配置更糟。机器相关的字段（免打扰日期）不导入。
    /// </remarks>
    public static string? ImportFrom(string path)
    {
        try
        {
            var text = File.ReadAllText(path);
            if (JsonSerializer.Deserialize<ResetSettings>(text, JsonOptions) is not { } loaded)
            {
                return "文件内容不是有效的设置";
            }

            // 机器相关字段留在本地，不跟着配置走。
            loaded.QuietUntilDate = DateTime.MinValue;
            loaded.HandledBreakKey = "";
            loaded.HandledPeriods = [];
            loaded.LegacyMoveToDesktopFolder = null;
            loaded.LegacyDeleteWithoutRecycleBin = null;
            loaded.NeverCloseProcesses = null;
            loaded.ForceRunAcrossTime = null;

            Current = loaded;
            Current.MigrateLegacyAcrossTime();
            Current.MigrateLegacyWhitelist();
            Current.MigrateLegacyCleanMode();
            Current.Save();
            return null;
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
    }

    #endregion

    #region 时刻解析

    /// <summary>把 <c>HH:mm</c> 解析成 <see cref="TimeSpan"/>。解析不了返回 null。</summary>
    public static TimeSpan? ParseTimePoint(string? text)
    {
        var parts = (text ?? string.Empty).Trim().Replace('：', ':').Split(':');
        if (parts.Length == 2 &&
            int.TryParse(parts[0], out var h) && int.TryParse(parts[1], out var m) &&
            h is >= 0 and <= 23 && m is >= 0 and <= 59)
        {
            return new TimeSpan(h, m, 0);
        }

        return null;
    }

    private static List<TimeSpan> ParseAll(IEnumerable<string>? texts)
    {
        var result = new List<TimeSpan>();
        if (texts is null)
        {
            return result;
        }

        foreach (var text in texts)
        {
            if (ParseTimePoint(text) is { } point && !result.Contains(point))
            {
                result.Add(point);
            }
        }

        result.Sort();
        return result;
    }

    /// <summary>连堂中断时刻。两节课之间跨过其中任意一个，就不算连堂。</summary>
    [JsonIgnore]
    public List<TimeSpan> ForceRunAcrossPoints => ParseAll(ForceRunAcrossTimes);

    /// <summary>关机时刻。</summary>
    [JsonIgnore]
    public List<TimeSpan> AutoShutdownPoints => ParseAll(AutoShutdownTimes);

    #endregion

    /// <summary>
    /// 把旧版本的单个 <see cref="ForceRunAcrossTime"/> 迁移进
    /// <see cref="ForceRunAcrossTimes"/>。
    /// </summary>
    /// <remarks>
    /// 只在列表为空时才迁移，免得把用户后来配的多个时刻覆盖掉。
    /// 迁移完把旧字段清空，下次存盘就不再写它了。
    /// </remarks>
    private void MigrateLegacyAcrossTime()
    {
        if (string.IsNullOrWhiteSpace(ForceRunAcrossTime))
        {
            return;
        }

        if (ForceRunAcrossTimes.Count == 0 && ParseTimePoint(ForceRunAcrossTime) is not null)
        {
            ForceRunAcrossTimes = [ForceRunAcrossTime.Trim()];
        }

        ForceRunAcrossTime = null;
    }

    /// <summary>
    /// 把老版本的 <see cref="NeverCloseProcesses"/> 并进 <see cref="ProcessWhitelist"/>。
    /// </summary>
    /// <remarks>
    /// 老字段只有进程名一种写法，迁进来就是「进程名:xxx」，行为完全沿用。
    /// 只在老字段非空时迁，迁完清空——下次存盘就不再写它了。
    /// </remarks>
    private void MigrateLegacyWhitelist()
    {
        if (NeverCloseProcesses is not { Count: > 0 })
        {
            return;
        }

        foreach (var item in NeverCloseProcesses)
        {
            var text = item?.Trim();
            if (!string.IsNullOrEmpty(text) &&
                !ProcessWhitelist.Contains(text, StringComparer.OrdinalIgnoreCase))
            {
                ProcessWhitelist.Add(text);
            }
        }

        NeverCloseProcesses = null;
    }

    /// <summary>
    /// 把老版本的两个开关并进 <see cref="CleanMode"/>。
    /// </summary>
    /// <remarks>
    /// 老版本优先级是「移动 &gt; 直接删除 &gt; 回收站」，按同样的顺序迁移，
    /// 老配置的行为一点不变。迁完清空，下次存盘就不再写旧字段。
    /// </remarks>
    private void MigrateLegacyCleanMode()
    {
        if (LegacyMoveToDesktopFolder == true)
        {
            CleanMode = DesktopCleanMode.MoveToFolder;
        }
        else if (LegacyDeleteWithoutRecycleBin == true)
        {
            CleanMode = DesktopCleanMode.DeletePermanently;
        }

        LegacyMoveToDesktopFolder = null;
        LegacyDeleteWithoutRecycleBin = null;
    }
}
