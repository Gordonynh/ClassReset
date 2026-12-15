using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using ClassIsland.ClassReset.Models;
using ClassIsland.Core.Abstractions.Services;
using ClassIsland.Core.Models.UriNavigation;
using ClassIsland.Shared;

namespace ClassIsland.ClassReset.Services;

/// <summary>
/// 外部触发：让「课后复原」能被一个链接、桌面快捷方式或自动化行动叫起来。
/// </summary>
/// <remarks>
/// <para>
/// 用的是 ClassIsland 自己注册的 <c>classisland:</c> 协议，不往注册表里塞自己的协议——
/// 本机没装 ClassIsland 时这些链接点不开，本来也不该点得开。
/// 入口形如 <c>classisland://plugins/classreset/run</c>，四个动作：
/// </para>
/// <list type="bullet">
/// <item><c>run</c> —— 立即执行（照弹倒计时，可取消）</item>
/// <item><c>preview</c> —— 演练，只报告不动手</item>
/// <item><c>capture</c> —— 录入桌面基线</item>
/// <item><c>shutdown-preview</c> —— 演练关机</item>
/// </list>
/// <para>
/// 所有动作都只是转调 <see cref="ClassResetService"/> 上设置页那几个同名入口，
/// 从不绕过倒计时、白名单或基线身份绑定。它是「按了一下按钮」的另一只手，不是后门。
/// </para>
/// </remarks>
internal sealed class ExternalTriggerService
{
    private const string PluginPath = "classreset";
    private readonly ClassResetService _reset;

    public ExternalTriggerService(ClassResetService reset)
    {
        _reset = reset;
    }

    /// <summary>注册链接处理器。必须在宿主服务就绪之后调用。</summary>
    public void Register()
    {
        try
        {
            var uri = IAppHost.GetService<IUriNavigationService>();
            uri.HandlePluginsNavigation(PluginPath, OnNavigated);
        }
        catch (Exception ex)
        {
            // URI 服务不是插件正常工作的前提，注册失败就只记一笔，
            // 不能让整个插件跟着崩（宿主会按堆栈把插件禁用掉）。
            _reset.RecordExternal($"注册外部触发链接失败：{ex.Message}");
        }
    }

    private void OnNavigated(UriNavigationEventArgs args)
    {
        if (!ResetSettings.Current.EnableUriTrigger)
        {
            _reset.RecordExternal("外部触发链接被设置关闭，已忽略");
            return;
        }

        var command = (args.ChildrenPathPatterns.Count > 0 ? args.ChildrenPathPatterns[0] : "run")
            .Trim().ToLowerInvariant();
        Invoke(command, QueryValue(args.Uri, "token"));
    }

    /// <summary>
    /// 执行一个外部动作。classisland: 链接和本机 127.0.0.1 链接都走这里，
    /// 令牌校验只做一次，命令也只在这一处分发。
    /// </summary>
    public void Invoke(string command, string? token)
    {
        var settings = ResetSettings.Current;

        // 令牌留空就是不设防；填了就必须完全一致。
        if (!string.IsNullOrEmpty(settings.UriTriggerToken) &&
            !string.Equals(token, settings.UriTriggerToken, StringComparison.Ordinal))
        {
            _reset.RecordExternal("外部触发链接令牌不匹配，已忽略");
            return;
        }

        switch (command)
        {
            case "run":
                _reset.RunNow();
                break;
            case "preview":
                _reset.Preview();
                break;
            case "capture":
                _reset.CaptureBaseline();
                break;
            case "shutdown-preview":
                _reset.PreviewShutdown();
                break;
            default:
                _reset.RecordExternal($"外部触发链接的命令无法识别：{command}");
                break;
        }
    }

    /// <summary>从 URI 的查询串里取一个参数，取不到返回空串。</summary>
    private static string QueryValue(Uri uri, string key)
    {
        if (string.IsNullOrEmpty(uri.Query))
        {
            return string.Empty;
        }

        foreach (var pair in uri.Query.TrimStart('?').Split('&'))
        {
            var eq = pair.IndexOf('=');
            if (eq < 0)
            {
                continue;
            }

            if (string.Equals(Uri.UnescapeDataString(pair[..eq]), key, StringComparison.OrdinalIgnoreCase))
            {
                return Uri.UnescapeDataString(pair[(eq + 1)..]);
            }
        }

        return string.Empty;
    }

    #region 链接与快捷方式

    /// <summary>生成一个可执行动作的链接。</summary>
    public static string BuildUri(string command, string? token = null)
    {
        var uri = $"classisland://plugins/{PluginPath}/{command}";
        if (!string.IsNullOrEmpty(token))
        {
            uri += $"?token={Uri.EscapeDataString(token)}";
        }

        return uri;
    }

    /// <summary>生成本机回环地址的触发链接，只能在这台电脑上打开。</summary>
    public static string BuildLocalUrl(string command, int port, string? token = null)
    {
        var uri = $"http://127.0.0.1:{port}/{command}";
        if (!string.IsNullOrEmpty(token))
        {
            uri += $"?token={Uri.EscapeDataString(token)}";
        }

        return uri;
    }

    /// <summary>四个动作的链接，设置页直接展示给用户复制。</summary>
    public static IReadOnlyList<(string Command, string Name, string Description)> Commands =>
    [
        ("run", "立即执行", "真的执行一遍，照弹倒计时，可随时点掉"),
        ("preview", "演练一次", "只报告会做什么，不动手"),
        ("capture", "录入桌面基线", "把当前桌面记成基线并备份第一级项目"),
        ("shutdown-preview", "演练关机", "走完整关机流程但不真关")
    ];

    /// <summary>
    /// 在桌面放一个指向「立即执行」的快捷方式。
    /// </summary>
    /// <returns>写成功的完整路径；失败返回 null（<paramref name="error"/> 给出原因）。</returns>
    public static string? CreateDesktopShortcut(out string? error)
    {
        error = null;
        try
        {
            // 这里用「公共桌面」并不合适：那台机器上的每个账号都会看到。
            // 只写当前用户的桌面，和插件其它部分一致。
            var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            if (string.IsNullOrEmpty(desktop) || !Directory.Exists(desktop))
            {
                error = "找不到当前用户的桌面目录";
                return null;
            }

            var token = ResetSettings.Current.UriTriggerToken;
            var uri = BuildUri("run", token);
            var path = Path.Combine(desktop, "课后复原.url");

            // .url 是纯文本 InternetShortcut，Windows 原生认，不依赖任何额外的库。
            var content = new StringBuilder()
                .AppendLine("[InternetShortcut]")
                .AppendLine("URL=" + uri)
                .AppendLine("IconIndex=0")
                .AppendLine("ShowCommand=7")
                .ToString();
            File.WriteAllText(path, content, Encoding.UTF8);

            return path;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return null;
        }
    }

    /// <summary>快捷方式的文件名，桌面比对时要把它排除掉。</summary>
    public const string ShortcutFileName = "课后复原.url";

    #endregion
}
