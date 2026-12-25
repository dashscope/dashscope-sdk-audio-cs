// Copyright (c) Alibaba, Inc. and its affiliates.
using System.Net;
using System.Text;

namespace DashScope.Tests;

/// <summary>一次 HTTP 请求的记录。</summary>
internal sealed record MiniHttpCall(
    string Method,
    string Path,
    Dictionary<string, string> Headers,
    string Body);

/// <summary>
/// 回环 HTTP 测试服务器（HttpListener）：按 (请求, 第 n 次调用) 返回预设响应，
/// 用于驱动 FunAsrFileTranscriber / FunAsrFlashFileTranscriber 的完整两段式与 SSE 流程。
/// </summary>
internal sealed class MiniHttpServer : IDisposable
{
    private readonly HttpListener _listener = new();
    private readonly object _lock = new();
    private readonly List<MiniHttpCall> _calls = new();
    private int _count;

    public string BaseUrl { get; }

    /// <summary>路由回调：入参为本次请求与第 n 次调用（从 1 起）。</summary>
    public Func<MiniHttpCall, int, (int Status, string Body, string? ContentType)>? Responder
    { get; set; }

    public IReadOnlyList<MiniHttpCall> Calls
    {
        get { lock (_lock) return _calls.ToArray(); }
    }

    public MiniHttpCall Last => Calls[^1];

    private MiniHttpServer(HttpListener listener, string baseUrl)
    {
        _listener = listener;
        BaseUrl = baseUrl;
    }

    public static MiniHttpServer Start(
        Func<MiniHttpCall, int, (int Status, string Body, string? ContentType)> responder)
    {
        int port = FreePort();
        var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();
        var server = new MiniHttpServer(listener, $"http://127.0.0.1:{port}");
        server.Responder = responder;
        _ = server.RunAsync();
        return server;
    }

    private static int FreePort()
    {
        var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        int port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return port;
    }

    private async Task RunAsync()
    {
        while (_listener.IsListening)
        {
            HttpListenerContext ctx;
            try
            {
                ctx = await _listener.GetContextAsync();
            }
            catch
            {
                return; // listener 已停止
            }
            int nth = Interlocked.Increment(ref _count);
            _ = HandleAsync(ctx, nth);
        }
    }

    private async Task HandleAsync(HttpListenerContext ctx, int nth)
    {
        try
        {
            string body;
            using (var reader = new StreamReader(ctx.Request.InputStream, Encoding.UTF8))
            {
                body = await reader.ReadToEndAsync();
            }

            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (string? key in ctx.Request.Headers.AllKeys)
            {
                if (key is not null) headers[key] = ctx.Request.Headers[key] ?? string.Empty;
            }

            var call = new MiniHttpCall(
                ctx.Request.HttpMethod,
                ctx.Request.Url!.AbsolutePath,
                headers,
                body);
            lock (_lock) _calls.Add(call);

            var (status, text, contentType) = Responder?.Invoke(call, nth)
                ?? (500, "{\"code\":\"NoResponder\"}", null);

            byte[] bytes = Encoding.UTF8.GetBytes(text);
            ctx.Response.StatusCode = status;
            ctx.Response.ContentType = contentType ?? "application/json";
            ctx.Response.ContentLength64 = bytes.Length;
            await ctx.Response.OutputStream.WriteAsync(bytes);
        }
        catch
        {
            // 客户端提前断开等，忽略
        }
        finally
        {
            try { ctx.Response.Close(); } catch { /* ignored */ }
        }
    }

    public void Dispose()
    {
        try { _listener.Stop(); } catch { /* ignored */ }
        try { _listener.Close(); } catch { /* ignored */ }
    }
}
