using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using ClassIsland.ClassReset.Models;

namespace ClassIsland.ClassReset.Services;

/// <summary>
/// 本机回环地址上的 HTTP 触发入口，例如 <c>http://127.0.0.1:18273/run</c>。
/// </summary>
/// <remarks>
/// 用最朴素的 TcpListener 实现，不依赖 HttpListener 的 URL ACL——
/// 普通用户账号不用去 netsh 预留网址也能监听本机回环。
/// 只绑 <see cref="IPAddress.Loopback"/>，局域网里其他机器连不上；
/// 令牌、倒计时、白名单这些约束全部复用 <see cref="ExternalTriggerService"/>，这里不开后门。
/// </remarks>
internal sealed class LocalHttpTriggerService : IDisposable
{
    private static readonly HashSet<string> Commands =
        new(StringComparer.OrdinalIgnoreCase) { "run", "preview", "capture", "shutdown-preview" };

    private readonly ClassResetService _reset;
    private readonly ExternalTriggerService _external;
    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private int _port;

    public LocalHttpTriggerService(ClassResetService reset, ExternalTriggerService external)
    {
        _reset = reset;
        _external = external;
    }

    /// <summary>服务是否正在监听。</summary>
    public bool IsRunning => _listener is not null;

    /// <summary>实际监听的端口；没启动为 0。</summary>
    public int Port => _port;

    /// <summary>
    /// 按当前设置启动监听。返回错误原因，成功返回 null。
    /// </summary>
    public string? Start()
    {
        Stop();
        var settings = ResetSettings.Current;
        if (!settings.EnableLocalHttpTrigger)
        {
            return null;
        }

        var port = settings.LocalHttpPort;
        if (port is < 1 or > 65535)
        {
            return $"端口不合法：{port}";
        }

        try
        {
            var listener = new TcpListener(IPAddress.Loopback, port);
            listener.Start();
            _listener = listener;
            _port = port;
            _cts = new CancellationTokenSource();
            _ = AcceptLoop(listener, _cts.Token);
            return null;
        }
        catch (Exception ex)
        {
            _listener = null;
            _port = 0;
            return $"监听 127.0.0.1:{port} 失败：{ex.Message}";
        }
    }

    /// <summary>停止监听。改端口或关插件时调用。</summary>
    public void Stop()
    {
        _cts?.Cancel();
        _cts?.Dispose();
        _cts = null;
        try
        {
            _listener?.Stop();
        }
        catch (Exception)
        {
            // 停监听失败不需要让用户知道，进程退出时系统也会回收。
        }
        _listener = null;
        _port = 0;
    }

    public void Dispose() => Stop();

    private async Task AcceptLoop(TcpListener listener, CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                var client = await listener.AcceptTcpClientAsync(token).ConfigureAwait(false);
                _ = Task.Run(() => HandleAsync(client, token), token);
            }
        }
        catch (OperationCanceledException)
        {
            // 正常停止。
        }
        catch (ObjectDisposedException)
        {
            // 正常停止。
        }
        catch (Exception ex)
        {
            _reset.RecordExternal($"本机触发服务已停止：{ex.Message}");
        }
    }

    private async Task HandleAsync(TcpClient client, CancellationToken token)
    {
        using (client)
        {
            try
            {
                client.ReceiveTimeout = 3000;
                client.SendTimeout = 3000;
                var stream = client.GetStream();
                var buffer = new byte[8192];
                var text = new StringBuilder();

                // 只取请求头；GET 链接没有请求体，读到空行就可以动手。
                while (text.Length < buffer.Length)
                {
                    var count = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), token)
                        .ConfigureAwait(false);
                    if (count == 0)
                    {
                        break;
                    }

                    text.Append(Encoding.UTF8.GetString(buffer, 0, count));
                    if (text.ToString().Contains("\r\n\r\n", StringComparison.Ordinal))
                    {
                        break;
                    }
                }

                var head = text.ToString();
                var firstLine = head.Split('\n')[0].Trim('\r', ' ');
                var fields = firstLine.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                var target = fields.Length >= 2 ? fields[1] : "/";
                var question = target.IndexOf('?');
                var command = (question < 0 ? target : target[..question]).TrimStart('/').Trim();
                var tokenValue = question < 0 ? null : QueryValue(target[(question + 1)..], "token");

                if (!Commands.Contains(command))
                {
                    await Respond(stream, 404, "未知命令：" + command, token).ConfigureAwait(false);
                    return;
                }

                // 本机网页也能悄悄请求 127.0.0.1，所以这里没设令牌就一律拒绝，不像 classisland: 链接那样可以留空。
                if (string.IsNullOrEmpty(ResetSettings.Current.UriTriggerToken))
                {
                    _reset.RecordExternal("本机链接触发需要先设链接令牌，已忽略");
                    await Respond(stream, 403, "未设置链接令牌，本机链接不响应。请先在插件设置里填写令牌。", token)
                        .ConfigureAwait(false);
                    return;
                }

                if (!_external.Invoke(command.Trim().ToLowerInvariant(), tokenValue))
                {
                    await Respond(stream, 403, "令牌不对，未触发。", token).ConfigureAwait(false);
                    return;
                }

                await Respond(stream, 200, "已触发：" + command, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // 停止监听时丢掉在途请求。
            }
            catch (Exception ex)
            {
                _reset.RecordExternal($"本机触发请求处理失败：{ex.Message}");
            }
        }
    }

    private static string? QueryValue(string query, string key)
    {
        foreach (var pair in query.Split('&'))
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

        return null;
    }

    private static async Task Respond(NetworkStream stream, int status, string message, CancellationToken token)
    {
        var body = Encoding.UTF8.GetBytes(message);
        var reason = status switch
        {
            200 => "OK",
            403 => "Forbidden",
            _ => "Not Found"
        };
        var head = Encoding.ASCII.GetBytes(
            $"HTTP/1.1 {status} {reason}\r\n" +
            "Content-Type: text/plain; charset=utf-8\r\n" +
            $"Content-Length: {body.Length}\r\n" +
            "Connection: close\r\n\r\n");
        await stream.WriteAsync(head.AsMemory(0, head.Length), token).ConfigureAwait(false);
        await stream.WriteAsync(body.AsMemory(0, body.Length), token).ConfigureAwait(false);
        await stream.FlushAsync(token).ConfigureAwait(false);
    }
}
