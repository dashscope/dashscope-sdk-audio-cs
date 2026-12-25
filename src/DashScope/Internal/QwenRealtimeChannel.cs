// Copyright (c) Alibaba, Inc. and its affiliates.
using System.Text.Json.Nodes;

namespace DashScope.Internal;

/// <summary>
/// Qwen Realtime 通道（<c>wss://dashscope.aliyuncs.com/api-ws/v1/realtime?model=...</c>）封装：
/// OpenAI Realtime API 风格事件协议。连接后等待 <c>session.created</c>，随后下发
/// <c>session.update</c>；收尾按 <see cref="QwenRealtimeFinishMode"/> 决定是否发收尾指令
/// 与是否等待终态回执（对话面 <c>session.finished</c>、live 方言 <c>session.closed</c>）。
/// 所有上行均为 JSON 文本帧（音频 base64 内嵌），服务端事件统一转发给 <see cref="OnServerEvent"/>。
/// </summary>
internal sealed class QwenRealtimeChannel : IAsyncDisposable
{
    private readonly Uri _url;
    private readonly string _apiKey;
    private readonly string? _workspaceId;
    private readonly TimeSpan _connectTimeout;
    private readonly TaskCompletionSource _createdTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _finishedTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private DashScopeWebSocketChannel? _channel;
    private volatile bool _closed;
    private volatile bool _localClose;
    private volatile DashScopeException? _fault;
    private int _finishSent;
    private int _faultReported;
    private int _disposed;

    public QwenRealtimeChannel(Uri url, string apiKey, string? workspaceId, TimeSpan connectTimeout)
    {
        _url = url;
        _apiKey = apiKey;
        _workspaceId = workspaceId;
        _connectTimeout = connectTimeout;
    }

    /// <summary>服务端下发的会话 ID（session.created.session.id，形如 sess_xxx）。</summary>
    public string? SessionId { get; private set; }

    /// <summary>所有服务端事件回调（type, 完整 JSON 根对象）。</summary>
    public Action<string?, JsonObject>? OnServerEvent { get; init; }

    /// <summary>不可恢复错误（error 事件导致建连失败、断连等）。</summary>
    public Action<DashScopeErrorEventArgs>? OnFault { get; init; }

    /// <summary>连接、等待 session.created，然后发送 session.update（可为 null 表示跳过）。</summary>
    public async Task ConnectAsync(
        string? sessionUpdateFrame,
        TimeSpan startTimeout,
        CancellationToken ct)
    {
        var channel = new DashScopeWebSocketChannel();
        channel.TextReceived += HandleText;
        channel.Closed += HandleClosed;
        _channel = channel;

        try
        {
            await channel.ConnectAsync(_url, _apiKey, _workspaceId, _connectTimeout, ct)
                .ConfigureAwait(false);
        }
        catch (DashScopeException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new DashScopeException(
                DashScopeErrorCode.NetworkError, $"WebSocket 连接失败: {ex.Message}",
                taskId: SessionId, innerException: ex);
        }

        // 等待服务端 session.created
        using (var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            timeoutCts.CancelAfter(startTimeout);
            try
            {
                await _createdTcs.Task.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                if (ct.IsCancellationRequested) throw;
                if (_createdTcs.Task.IsFaulted) await _createdTcs.Task.ConfigureAwait(false);
                throw new DashScopeException(
                    DashScopeErrorCode.StartTimeout,
                    $"等待 session.created 超时（{startTimeout.TotalSeconds:0.#}s）: {_url}");
            }
        }

        if (sessionUpdateFrame is not null)
        {
            await channel.SendTextAsync(sessionUpdateFrame, ct).ConfigureAwait(false);
        }
    }

    /// <summary>发送一帧已构造完整的事件 JSON。</summary>
    public Task SendRawEventAsync(string frame, CancellationToken ct)
    {
        var channel = _channel ?? throw NotConnected();
        if (!channel.IsOpen) throw NotConnected();
        return channel.SendTextAsync(frame, ct);
    }

    /// <summary>按 <paramref name="mode"/> 收尾（发不发 session.finish、是否等回执）。</summary>
    /// <remarks>
    /// <see cref="QwenRealtimeFinishMode.FinishAndWait"/> 下，若服务端以关闭连接代替
    /// <c>session.finished</c>（qwen-audio-realtime 一类的行为），同样按正常结束返回，
    /// 不再等满 <paramref name="stopTimeout"/>。
    /// </remarks>
    public async Task FinishAsync(
        string finishFrame, QwenRealtimeFinishMode mode, TimeSpan stopTimeout, CancellationToken ct)
    {
        var channel = _channel;
        if (channel is null || _closed) return; // 连接已断开：会话必然已结束

        if (mode != QwenRealtimeFinishMode.CloseOnly
            && Interlocked.CompareExchange(ref _finishSent, 1, 0) == 0)
        {
            try
            {
                await channel.SendTextAsync(finishFrame, ct).ConfigureAwait(false);
            }
            catch (DashScopeException ex) when (ex.Code is DashScopeErrorCode.SocketClosed
                                                or DashScopeErrorCode.NetworkError)
            {
                return; // 发送即发现连接已断，等同 finish 已生效
            }
        }

        // 不等回执：直接断开。如需收完最后一帧下行音频，调用方应在收尾前自行等待完成事件。
        if (mode != QwenRealtimeFinishMode.FinishAndWait)
        {
            await AbortAsync().ConfigureAwait(false);
            return;
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(stopTimeout);
        try
        {
            await _finishedTcs.Task.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            if (ct.IsCancellationRequested) throw;
            if (_finishedTcs.Task.IsFaulted)
            {
                if (_closed) return; // 收尾阶段被动断连：正常结束
                await _finishedTcs.Task.ConfigureAwait(false);
            }
            throw new DashScopeException(
                DashScopeErrorCode.StopTimeout,
                $"等待 session.finished 超时（{stopTimeout.TotalSeconds:0.#}s），SessionId={SessionId}");
        }
        catch (DashScopeException) when (_closed)
        {
            // 已发出 session.finish，服务端以关闭连接代替 session.finished
        }

        // 终态回执已落地：本端主动断开。live 方言（session.closed）的服务端发完帧不关连接，
        // 不主动断就要死等一次永远不会来的 TCP 关闭；session.finished 一族同样提前收敛。
        await AbortAsync().ConfigureAwait(false);
    }

    /// <summary>直接断开（不发协议帧）。</summary>
    public async Task AbortAsync()
    {
        var channel = _channel;
        if (channel is null) return;
        _channel = null;
        _localClose = true; // 本端主动断，不算故障
        _fault ??= new DashScopeException(DashScopeErrorCode.SocketClosed, "会话已取消。", taskId: SessionId);
        await channel.DisposeAsync().ConfigureAwait(false);
        var ex = new DashScopeException(DashScopeErrorCode.SocketClosed, "会话已取消。", taskId: SessionId);
        _createdTcs.TrySetException(ex);
        _finishedTcs.TrySetException(ex);
    }

    private void HandleText(string json)
    {
        JsonNode? node;
        try
        {
            node = JsonNode.Parse(json) as JsonObject;
        }
        catch
        {
            return;
        }
        if (node is null) return;

        var type = node.Prop("type").AsString();
        switch (type)
        {
            case "session.created":
                SessionId = node.Prop("session").Prop("id").AsString();
                _createdTcs.TrySetResult();
                break;

            // 终态回执两式：对话面 session.finish → session.finished；
            // live 方言 session.close → session.closed（最终计费秒数在该报文里）。
            // 实测：服务端发完 session.closed 不会及时关 TCP，等回执的一方必须自己断连
            //（见 FinishAsync），否则挂满 StopTimeout。
            // 先把帧派发给上层再放行收尾等待者，Usage/on_closed 一定先于 FinishAsync 返回落地。
            case "session.finished":
            case "session.closed":
                OnServerEvent?.Invoke(type, (JsonObject)node);
                _finishedTcs.TrySetResult();
                return;

            case "error":
            {
                var err = node.Prop("error");
                var code = err.Prop("code").AsString();
                var message = err.Prop("message").AsString();
                // 建连阶段收到 error → 让 ConnectAsync 立即失败；
                // 会话中的 error 事件由 OnServerEvent 转发给上层映射为 ErrorOccurred。
                _createdTcs.TrySetException(new DashScopeException(
                    DashScopeErrorCode.ServerError,
                    $"服务端错误: {message ?? "unknown"}",
                    serverErrorCode: code,
                    serverErrorMessage: message,
                    taskId: SessionId));
                break;
            }

            default:
                break;
        }

        OnServerEvent?.Invoke(type, (JsonObject)node);
    }

    private void HandleClosed(Exception? error)
    {
        _closed = true;

        // 本端主动断开（Abort / Dispose）或已请求收尾（session.finish 已发出）后的断连
        // 都是预期行为：按正常结束收敛，不上报故障。
        if (_localClose || _finishSent == 1)
        {
            _finishedTcs.TrySetResult();
            return;
        }

        var ex = error is null
            ? new DashScopeException(DashScopeErrorCode.SocketClosed, "连接被服务端关闭。", taskId: SessionId)
            : new DashScopeException(
                DashScopeErrorCode.NetworkError, $"连接异常中断: {error.Message}",
                taskId: SessionId, innerException: error);
        _fault = ex; // 后续发送操作透出真实断连原因，而不是笼统的「连接未建立」

        bool pending = !_createdTcs.Task.IsCompleted || !_finishedTcs.Task.IsCompleted;
        _createdTcs.TrySetException(ex);
        _finishedTcs.TrySetException(ex);

        if (pending && Interlocked.CompareExchange(ref _faultReported, 1, 0) == 0)
        {
            OnFault?.Invoke(new DashScopeErrorEventArgs
            {
                Code = ex.Code,
                ServerErrorMessage = ex.Message,
                TaskId = SessionId,
                InnerException = error,
            });
        }
    }

    /// <summary>连接不可用。若因服务端断连导致，透出断连原因（<see cref="DashScopeErrorCode.SocketClosed"/> / <see cref="DashScopeErrorCode.NetworkError"/>）。</summary>
    private DashScopeException NotConnected()
        => _fault ?? new DashScopeException(
            DashScopeErrorCode.StateInvalid, "连接未建立或已关闭。", taskId: SessionId);

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        var channel = _channel;
        _channel = null;
        _localClose = true;
        if (channel is not null)
        {
            await channel.DisposeAsync().ConfigureAwait(false);
        }
    }
}
