// Copyright (c) Alibaba, Inc. and its affiliates.
using System.Text.Json.Nodes;

namespace DashScope.Internal;

/// <summary>
/// 百炼推理通道（<c>wss://dashscope.aliyuncs.com/api-ws/v1/inference</c>）的
/// run-task / continue-task / finish-task 双工任务协议封装。
/// Fun-ASR 实时识别与 CosyVoice 流式合成共用此状态机，仅 payload 与音频方向不同。
///
/// 时序：连接 → run-task → task-started →（音频/continue-task …）→
/// finish-task → task-finished | task-failed。
/// </summary>
internal sealed class TaskProtocolConnection : IAsyncDisposable
{
    private readonly Uri _url;
    private readonly string _apiKey;
    private readonly string? _workspaceId;
    private readonly TimeSpan _connectTimeout;
    private readonly TaskCompletionSource _startedTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<JsonObject?> _finishedTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private DashScopeWebSocketChannel? _channel;
    private int _finishSent;
    private int _faultReported;
    private int _disposed;
    // 本端主动断连标记（CancelAsync / DisposeAsync 置位）。接收循环收尾时靠它分清
    // 「自己关的」和「服务端关的」，否则 Dispose 一个没收尾的连接也会被报成服务端故障。
    private volatile bool _localClose;

    public TaskProtocolConnection(Uri url, string apiKey, string? workspaceId, TimeSpan connectTimeout)
    {
        _url = url;
        _apiKey = apiKey;
        _workspaceId = workspaceId;
        _connectTimeout = connectTimeout;
        TaskId = Guid.NewGuid().ToString("N"); // 32 位无连字符 UUID
    }

    /// <summary>本次任务的 task_id（header.task_id），全生命周期所有帧一致。</summary>
    public string TaskId { get; }

    /// <summary>收到 result-generated 帧（参数为 payload 子树）。</summary>
    public Action<JsonObject?>? OnResultGenerated { get; init; }

    /// <summary>收到二进制音频帧（TTS 下行）。</summary>
    public Action<byte[]>? OnBinary { get; init; }

    /// <summary>任务失败或意外断连（每个连接至多上报一次）。</summary>
    public Action<DashScopeErrorEventArgs>? OnFault { get; init; }

    public bool IsStarted => _startedTcs.Task.IsCompletedSuccessfully;

    /// <summary>
    /// 建立连接并发送 run-task，等待 task-started。
    /// <paramref name="streaming"/> 是 header.streaming 的取值：CosyVoice/Fun-ASR 这类
    /// 边送边处理的方言是 <c>duplex</c>；Sambert 只接受 <c>out</c>（文本一次性放在
    /// run-task 的 payload.input.text 里，后续没有 continue-task / finish-task）。
    /// </summary>
    public async Task StartAsync(JsonObject runTaskPayload, TimeSpan startTimeout, CancellationToken ct,
        string streaming = "duplex")
    {
        var channel = new DashScopeWebSocketChannel();
        channel.TextReceived += HandleText;
        channel.BinaryReceived += b => OnBinary?.Invoke(b);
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
                taskId: TaskId, innerException: ex);
        }

        var frame = JsonBuilder.Build(w =>
        {
            w.WriteStartObject();
            w.WriteStartObject("header");
            w.WriteString("action", "run-task");
            w.WriteString("task_id", TaskId);
            w.WriteString("streaming", streaming);
            w.WriteEndObject();
            w.WritePropertyName("payload");
            w.WriteRawValue(runTaskPayload.ToJsonString());
            w.WriteEndObject();
        });
        await channel.SendTextAsync(frame, ct).ConfigureAwait(false);

        await AwaitWithTimeout(_startedTcs.Task, startTimeout, ct,
            DashScopeErrorCode.StartTimeout,
            $"等待 task-started 超时（{startTimeout.TotalSeconds:0.#}s），TaskId={TaskId}").ConfigureAwait(false);
    }

    /// <summary>发送一帧自定义 Text 指令（continue-task 等，由上层组好完整报文）。</summary>
    public Task SendTextAsync(string frame, CancellationToken ct)
    {
        var channel = _channel ?? throw NotConnected();
        return channel.SendTextAsync(frame, ct);
    }

    /// <summary>发送一帧二进制音频（ASR 上行，须在 task-started 之后）。</summary>
    public Task SendBinaryAsync(ReadOnlyMemory<byte> data, CancellationToken ct)
    {
        var channel = _channel ?? throw NotConnected();
        return channel.SendBinaryAsync(data, ct);
    }

    /// <summary>发送 finish-task 并等待 task-finished。返回 task-finished 的 payload（可为 null）。</summary>
    public Task<JsonObject?> FinishAsync(string? inputDirective, TimeSpan stopTimeout, CancellationToken ct)
    {
        if (Interlocked.CompareExchange(ref _finishSent, 1, 0) != 0)
        {
            // 已发送过 finish-task，直接等结果
            return AwaitFinishedAsync(stopTimeout, ct);
        }

        var frame = JsonBuilder.Build(w =>
        {
            w.WriteStartObject();
            w.WriteStartObject("header");
            w.WriteString("action", "finish-task");
            w.WriteString("task_id", TaskId);
            w.WriteString("streaming", "duplex");
            w.WriteEndObject();
            w.WriteStartObject("payload");
            w.WriteStartObject("input");
            if (inputDirective is not null) w.WriteString("directive", inputDirective);
            w.WriteEndObject();
            w.WriteEndObject();
            w.WriteEndObject();
        });

        return SendAndAwaitAsync(frame, stopTimeout, ct);

        async Task<JsonObject?> SendAndAwaitAsync(string f, TimeSpan timeout, CancellationToken token)
        {
            var channel = _channel ?? throw NotConnected();
            await channel.SendTextAsync(f, token).ConfigureAwait(false);
            return await AwaitFinishedAsync(timeout, token).ConfigureAwait(false);
        }
    }

    private async Task<JsonObject?> AwaitFinishedAsync(TimeSpan stopTimeout, CancellationToken ct)
    {
        return await AwaitWithTimeout(_finishedTcs.Task, stopTimeout, ct,
            DashScopeErrorCode.StopTimeout,
            $"等待 task-finished 超时（{stopTimeout.TotalSeconds:0.#}s），TaskId={TaskId}")
            .ConfigureAwait(false);
    }

    /// <summary>
    /// 什么都不发，只等 task-finished。Sambert 这类 <c>streaming=out</c> 的方言不支持
    /// finish-task：文本在 run-task 里一次交完，服务端送完音频自己收尾。
    /// </summary>
    public Task<JsonObject?> WaitFinishedAsync(TimeSpan stopTimeout, CancellationToken ct)
        => AwaitFinishedAsync(stopTimeout, ct);

    /// <summary>
    /// 直接关闭连接（等价 C++ cancel：不发协议帧，丢弃在途结果）。幂等，本身不抛。
    /// 挂起中的 <c>FinishAsync</c>（即业务侧的 StopAsync）会以 <see cref="DashScopeErrorCode.SocketClosed"/>
    /// 「任务已取消。」结束；本端主动取消不再额外上报 Fault，也不伪造服务端断连。
    /// </summary>
    public async Task CancelAsync()
    {
        // 顺序是关键：先把挂起的等待定成「本端取消」，再去断连。
        // 反过来写（先 DisposeAsync 再 TrySetException）时，断连会让接收循环走到 HandleClosed，
        // 它抢先按「连接被服务端关闭」把异常写进等待位，并因 pending 额外上报一次 Fault：
        // 明明调用方自己 Cancel，业务看到的却是服务端断连的文案与事件（真机实测复现）。
        // 提前定成异常后，HandleClosed 里 pending 为 false，既不改写文案也不再报错。
        _localClose = true;
        var ex = new DashScopeException(DashScopeErrorCode.SocketClosed, "任务已取消。", taskId: TaskId);
        _startedTcs.TrySetException(ex);
        _finishedTcs.TrySetException(ex);

        var channel = Interlocked.Exchange(ref _channel, null);
        if (channel is null) return;
        await channel.DisposeAsync().ConfigureAwait(false);
    }

    private void HandleText(string json)
    {
        JsonNode? node;
        try
        {
            node = JsonNode.Parse(json);
        }
        catch
        {
            return;
        }

        var header = node.Prop("header");
        var evt = header.Prop("event").AsString();
        var payload = node.Prop("payload") as JsonObject;

        switch (evt)
        {
            case "task-started":
                _startedTcs.TrySetResult();
                break;

            case "result-generated":
                if (_startedTcs.Task.IsCompleted)
                {
                    OnResultGenerated?.Invoke(payload);
                }
                break;

            case "task-finished":
                _finishedTcs.TrySetResult(payload);
                break;

            case "task-failed":
            {
                var serverCode = header.Prop("error_code").AsString();
                var serverMsg = header.Prop("error_message").AsString();
                var ex = new DashScopeException(
                    DashScopeErrorCode.ServerError,
                    $"服务端任务失败: {serverMsg ?? "未知错误"}",
                    serverErrorCode: serverCode,
                    serverErrorMessage: serverMsg,
                    taskId: TaskId);
                _startedTcs.TrySetException(ex);
                _finishedTcs.TrySetException(ex);
                ReportFault(ex, serverCode, serverMsg);
                break;
            }

            default:
                break;
        }
    }

    private void HandleClosed(Exception? error)
    {
        DashScopeException ex;
        if (error is null)
        {
            // CancelAsync/DisposeAsync 走的是本端主动断连，不能报成服务端把连接关了：
            // 客户拿着这句去查网关和服务端日志，查不到任何东西（真机踩过）。
            // CancelAsync 走不到这里（等待位已提前定成「任务已取消」，pending 为 false 不再上报），
            // 所以这句只对应「没等到 task-finished 就 Dispose」这一种本端行为。
            string what = _localClose
                ? "连接已由本端关闭（StopAsync 未完成）"
                : "连接被服务端关闭";
            ex = new DashScopeException(
                DashScopeErrorCode.SocketClosed, $"{what}，TaskId={TaskId}", taskId: TaskId);
        }
        else
        {
            ex = new DashScopeException(
                DashScopeErrorCode.NetworkError, $"连接异常中断: {error.Message}",
                taskId: TaskId, innerException: error);
        }

        bool pending = !_startedTcs.Task.IsCompleted || !_finishedTcs.Task.IsCompleted;
        _startedTcs.TrySetException(ex);
        _finishedTcs.TrySetException(ex);

        // 已正常收尾（收到过 task-finished/task-failed）后的关闭不再上报
        if (pending && Interlocked.CompareExchange(ref _faultReported, 1, 0) == 0)
        {
            OnFault?.Invoke(new DashScopeErrorEventArgs
            {
                Code = ex.Code,
                ServerErrorMessage = ex.Message,
                TaskId = TaskId,
                InnerException = error,
            });
        }
    }

    private void ReportFault(DashScopeException ex, string? serverCode, string? serverMsg)
    {
        if (Interlocked.CompareExchange(ref _faultReported, 1, 0) != 0) return;
        OnFault?.Invoke(new DashScopeErrorEventArgs
        {
            Code = ex.Code,
            ServerErrorCode = serverCode,
            ServerErrorMessage = serverMsg,
            TaskId = TaskId,
            InnerException = ex,
        });
    }

    private DashScopeException NotConnected()
        => new(DashScopeErrorCode.StateInvalid, $"连接未建立或已关闭，TaskId={TaskId}", taskId: TaskId);

    private async Task<T> AwaitWithTimeout<T>(
        Task<T> task, TimeSpan timeout, CancellationToken ct, int timeoutCode, string timeoutMessage)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout);
        try
        {
            return await task.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            if (ct.IsCancellationRequested) throw;
            if (task.IsFaulted)
            {
                // task-failed / 断连已把挂起等待置为异常 → 透出真实原因
                await task.ConfigureAwait(false);
            }
            throw new DashScopeException(timeoutCode, timeoutMessage, taskId: TaskId);
        }
    }

    private async Task AwaitWithTimeout(
        Task task, TimeSpan timeout, CancellationToken ct, int timeoutCode, string timeoutMessage)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout);
        try
        {
            await task.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            if (ct.IsCancellationRequested) throw;
            if (task.IsFaulted)
            {
                await task.ConfigureAwait(false);
            }
            throw new DashScopeException(timeoutCode, timeoutMessage, taskId: TaskId);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        var channel = Interlocked.Exchange(ref _channel, null);
        if (channel is null) return;
        // 标记必须在断连之前立好，HandleClosed 才分得清是谁关的
        _localClose = true;
        await channel.DisposeAsync().ConfigureAwait(false);
    }
}
