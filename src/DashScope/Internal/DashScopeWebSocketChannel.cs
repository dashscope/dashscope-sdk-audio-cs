// Copyright (c) Alibaba, Inc. and its affiliates.
using System.Net.WebSockets;
using System.Text;

namespace DashScope.Internal;

/// <summary>
/// WebSocket 传输层封装：负责百炼握手鉴权头、全双工收发与事件分发。
/// 与 C++ 实现一致，握手头为 <c>Authorization: bearer &lt;apikey&gt;</c>（bearer 全小写），
/// 可选 <c>X-DashScope-WorkSpace</c>；另带 <c>x-dashscope-sdk-client</c>（SDK 与版本，
/// 网关原样透传给后端服务）。
/// </summary>
internal sealed class DashScopeWebSocketChannel : IAsyncDisposable
{
    private const int ReceiveBufferSize = 16 * 1024;

    private readonly ClientWebSocket _socket = new();
    private readonly CancellationTokenSource _loopCts = new();
    private Task? _receiveLoop;
    private int _closedReported;

    /// <summary>收到完整 Text 帧（一条 JSON 报文）。</summary>
    public event Action<string>? TextReceived;

    /// <summary>收到完整 Binary 帧（纯音频字节）。</summary>
    public event Action<byte[]>? BinaryReceived;

    /// <summary>连接结束。参数为导致断开的网络异常；服务端/本端正常关闭时为 null。</summary>
    public event Action<Exception?>? Closed;

    public bool IsOpen => _socket.State == WebSocketState.Open;

    public async Task ConnectAsync(
        Uri url,
        string apiKey,
        string? workspaceId,
        TimeSpan connectTimeout,
        CancellationToken ct)
    {
        _socket.Options.SetRequestHeader("Authorization", "bearer " + apiKey);
        if (!string.IsNullOrEmpty(workspaceId))
        {
            _socket.Options.SetRequestHeader("X-DashScope-WorkSpace", workspaceId);
        }
        _socket.Options.SetRequestHeader("user-agent", DashScopeInfo.UserAgent);
        // 网关按 x-dashscope 前缀透传给后端服务，SDK 版本由此可在服务端侧统计
        _socket.Options.SetRequestHeader(DashScopeInfo.SdkClientHeader, DashScopeInfo.SdkClient);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(connectTimeout);
        try
        {
            await _socket.ConnectAsync(url, timeoutCts.Token).ConfigureAwait(false);
        }
        catch (WebSocketException ex)
        {
            // 握手被 HTTP 层拒绝（401/403 → 鉴权失败；其余 → 连接失败）
            int code = ex.Message.Contains("401") || ex.Message.Contains("403")
                ? DashScopeErrorCode.AuthFailed
                : DashScopeErrorCode.ConnectionTimeout;
            throw new DashScopeException(code, $"WebSocket 握手失败: {ex.Message}", innerException: ex);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new DashScopeException(
                DashScopeErrorCode.ConnectionTimeout,
                $"WebSocket 连接超时（{connectTimeout.TotalSeconds:0.#}s）: {url}");
        }

        _receiveLoop = Task.Run(ReceiveLoopAsync);
    }

    public async Task SendTextAsync(string text, CancellationToken ct)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        try
        {
            await _socket.SendAsync(bytes, WebSocketMessageType.Text, endOfMessage: true, ct)
                .ConfigureAwait(false);
        }
        catch (WebSocketException ex)
        {
            throw Unusable(ex);
        }
    }

    public async Task SendBinaryAsync(ReadOnlyMemory<byte> data, CancellationToken ct)
    {
        try
        {
            await _socket.SendAsync(data, WebSocketMessageType.Binary, endOfMessage: true, ct)
                .ConfigureAwait(false);
        }
        catch (WebSocketException ex)
        {
            throw Unusable(ex);
        }
    }

    /// <summary>
    /// 对端把连接掐掉之后，ClientWebSocket 会漏出裸 <see cref="WebSocketException"/>
    /// （状态 Aborted），而业务代码一律 <c>catch (DashScopeException)</c>——异常类型逃到
    /// 公共 API 上就等于漏接。发送路径统一换成 SDK 自己的异常；
    /// 取消语义（OperationCanceledException）不在此列，原样透出。
    /// </summary>
    private static DashScopeException Unusable(WebSocketException ex)
        => new(DashScopeErrorCode.SocketClosed, $"连接已不可用，本帧未能发出: {ex.Message}",
            innerException: ex);

    /// <summary>不再等待对端，直接断开。</summary>
    public async Task AbortAsync()
    {
        _loopCts.Cancel();
        try
        {
            if (_socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
                await _socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "abort", cts.Token)
                    .ConfigureAwait(false);
            }
        }
        catch
        {
            // 忽略断开过程中的所有异常
        }
        await CompleteLoopAsync().ConfigureAwait(false);
    }

    private async Task ReceiveLoopAsync()
    {
        var buffer = new byte[ReceiveBufferSize];
        var message = new MemoryStream();
        Exception? error = null;
        try
        {
            while (true)
            {
                message.SetLength(0);
                WebSocketReceiveResult result;
                bool peerClosed = false;
                do
                {
                    result = await _socket
                        .ReceiveAsync(new ArraySegment<byte>(buffer), _loopCts.Token)
                        .ConfigureAwait(false);
                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        peerClosed = true; // 对端发起关闭，正常结束
                        break;
                    }
                    message.Write(buffer, 0, result.Count);
                }
                while (!result.EndOfMessage);

                if (peerClosed) break;

                if (result.MessageType == WebSocketMessageType.Binary)
                {
                    BinaryReceived?.Invoke(message.ToArray());
                }
                else
                {
                    TextReceived?.Invoke(
                        Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length));
                }
            }
        }
        catch (OperationCanceledException)
        {
            // 本端主动 Abort
        }
        catch (Exception ex)
        {
            error = ex;
        }
        finally
        {
            try
            {
                if (_socket.State == WebSocketState.Open)
                {
                    using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
                    await _socket.CloseOutputAsync(
                        WebSocketCloseStatus.NormalClosure, "bye", cts.Token).ConfigureAwait(false);
                }
            }
            catch
            {
                // ignored
            }
            ReportClosed(error);
        }
    }

    private void ReportClosed(Exception? error)
    {
        if (Interlocked.CompareExchange(ref _closedReported, 1, 0) != 0) return;
        Closed?.Invoke(error);
    }

    private async Task CompleteLoopAsync()
    {
        var loop = _receiveLoop;
        if (loop is null) return;
        try
        {
            await loop.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        }
        catch
        {
            // ignored
        }
    }

    public async ValueTask DisposeAsync()
    {
        await AbortAsync().ConfigureAwait(false);
        _loopCts.Dispose();
        _socket.Dispose();
    }
}
