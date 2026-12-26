using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace GitHubSwitcher.Services;

/// <summary>
/// 通过 Chrome DevTools Protocol 读取浏览器 cookie 的极简客户端。
///
/// 为什么需要它：Chrome 运行时会把 Cookies 数据库文件独占锁住
/// （连只读/共享读都打不开），此时唯一能拿到新登录 cookie 的途径就是 CDP。
/// </summary>
public static class CdpCookieReader
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(3) };

    /// <summary>一个 cookie 的最小信息。</summary>
    public sealed class CdpCookie
    {
        public string Name { get; set; } = "";
        public string Value { get; set; } = "";
        public string Domain { get; set; } = "";
        public string Path { get; set; } = "/";
    }

    /// <summary>某个端口上的 Chrome 是否开着调试接口。</summary>
    public static async Task<bool> IsAliveAsync(int port, CancellationToken ct = default)
    {
        try
        {
            using var resp = await Http.GetAsync($"http://127.0.0.1:{port}/json/version", ct)
                                      .ConfigureAwait(false);
            return resp.IsSuccessStatusCode;
        }
        catch { return false; }
    }

    /// <summary>
    /// 通过调试端口读取全部 cookie。
    /// 端口未开 / 连接失败 / 超时都返回 null（调用方继续等，不要当失败）。
    /// </summary>
    public static async Task<List<CdpCookie>?> GetCookiesAsync(int port, CancellationToken ct = default)
    {
        // 注意：Network.getAllCookies 是「page 目标」的命令，不能发到 browser 级 WS
        // （会报 -32601 wasn't found）。所以从 /json/list 找 page 目标的 ws 地址。
        string? wsUrl = null;
        try
        {
            var json = await Http.GetStringAsync($"http://127.0.0.1:{port}/json/list", ct)
                                  .ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            foreach (var t in doc.RootElement.EnumerateArray())
            {
                var type = t.TryGetProperty("type", out var ty) ? ty.GetString() : null;
                if (!string.Equals(type, "page", StringComparison.OrdinalIgnoreCase)) continue;
                if (t.TryGetProperty("webSocketDebuggerUrl", out var ws))
                {
                    wsUrl = ws.GetString();
                    break;
                }
            }
        }
        catch { return null; }
        if (string.IsNullOrWhiteSpace(wsUrl)) return null;

        try
        {
            using var socket = new ClientWebSocket();
            socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(2);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(8));
            await socket.ConnectAsync(new Uri(wsUrl), cts.Token).ConfigureAwait(false);

            var req = JsonSerializer.SerializeToUtf8Bytes(new
            {
                id = 1,
                method = "Network.getAllCookies"
            });
            await socket.SendAsync(req, WebSocketMessageType.Text, true, cts.Token)
                        .ConfigureAwait(false);

            // 读帧直到拿到 id=1 的响应
            var buffer = new byte[64 * 1024];
            var sb = new StringBuilder();
            while (!cts.IsCancellationRequested)
            {
                sb.Clear();
                while (true)
                {
                    var r = await socket.ReceiveAsync(buffer, cts.Token).ConfigureAwait(false);
                    if (r.MessageType == WebSocketMessageType.Close) return null;
                    sb.Append(Encoding.UTF8.GetString(buffer, 0, r.Count));
                    if (r.EndOfMessage) break;
                }

                using var doc = JsonDocument.Parse(sb.ToString());
                if (doc.RootElement.TryGetProperty("id", out var id) && id.GetInt32() == 1)
                {
                    var list = new List<CdpCookie>();
                    if (doc.RootElement.TryGetProperty("result", out var result) &&
                        result.TryGetProperty("cookies", out var arr))
                    {
                        foreach (var c in arr.EnumerateArray())
                        {
                            list.Add(new CdpCookie
                            {
                                Name = c.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "",
                                Value = c.TryGetProperty("value", out var v) ? v.GetString() ?? "" : "",
                                Domain = c.TryGetProperty("domain", out var d) ? d.GetString() ?? "" : "",
                                Path = c.TryGetProperty("path", out var p) ? p.GetString() ?? "" : "/"
                            });
                        }
                    }
                    return list;
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { return null; }
        return null;
    }

    /// <summary>从 cookie 列表里拼出「user_session」值（github.com）。</summary>
    public static string? FindUserSession(IEnumerable<CdpCookie> cookies)
    {
        foreach (var c in cookies)
        {
            if (string.Equals(c.Name, "user_session", StringComparison.OrdinalIgnoreCase) &&
                c.Domain.Contains("github", StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(c.Value))
                return c.Value;
        }
        return null;
    }

    /// <summary>从 cookie 列表里取 dotcom_user（github.com）。</summary>
    public static string? FindLogin(IEnumerable<CdpCookie> cookies)
    {
        foreach (var c in cookies)
        {
            if (string.Equals(c.Name, "dotcom_user", StringComparison.OrdinalIgnoreCase) &&
                c.Domain.Contains("github", StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(c.Value))
                return c.Value;
        }
        return null;
    }
}
