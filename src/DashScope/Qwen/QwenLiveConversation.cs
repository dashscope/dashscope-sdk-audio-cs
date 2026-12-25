// Copyright (c) Alibaba, Inc. and its affiliates.
using System.Text.Json;
using System.Text.Json.Nodes;
using DashScope.Internal;

namespace DashScope.Qwen;

/// <summary>Live 面任务委派方式（<c>session.delegation.type</c>，必选）。</summary>
public enum QwenLiveDelegationMode
{
    /// <summary>任务交应用侧执行：从 <see cref="QwenLiveConversation.DelegationCreated"/> 收任务，用 SendThinking/SendInstruction/SendCommentary 回传（默认）。</summary>
    Client,

    /// <summary>任务交后台 Responses 模型执行（须同时给 <c>ResponsesModel</c>）；后台事件从 <see cref="QwenLiveConversation.BackendEvent"/> 读。</summary>
    Responses,

    /// <summary>不委派。真机实测：会话能建、输入能转写，但模型永不开口（下行全静音、无字幕）——仅留作调试。</summary>
    None,
}

/// <summary>Live 方言的轮次检测取值（与对话面的 <see cref="QwenTurnDetectionMode"/> 不是同一张表）。</summary>
public enum QwenLiveTurnMode
{
    /// <summary>全双工（服务端默认）：qwen-audio-4.0-realtime-preview 前端只支持这一档。</summary>
    Duplex,

    /// <summary>服务端 VAD 断句：qwen-audio-3.1-realtime-flash 前端只支持这一档。</summary>
    ServerVad,
}

/// <summary><see cref="QwenLiveConversation"/> 配置。</summary>
public sealed class QwenLiveConversationOptions
{
    /// <summary>百炼 API Key（sk-xxx）。未设置时读取环境变量 DASHSCOPE_API_KEY。</summary>
    public string? ApiKey { get; set; }

    /// <summary>Realtime 端点（与对话面同一入口，model 自动以查询参数拼接）。</summary>
    public string Url { get; set; } = "wss://dashscope.aliyuncs.com/api-ws/v1/realtime";

    /// <summary>业务空间 ID（X-DashScope-WorkSpace 头），可选。官方口径：Live 建议业务空间专属域名。</summary>
    public string? WorkspaceId { get; set; }

    /// <summary>Live 入口模型，经 URL query 下发；只认 qwen-audio-*-live 族名。</summary>
    public string Model { get; set; } = "qwen-audio-3.1-live";

    /// <summary>
    /// 前台语音模型（进 <c>session.model</c>，必选）：qwen-audio-4.0-realtime-preview（配 Duplex）
    /// 或 qwen-audio-3.1-realtime-flash（只支持 ServerVad，发 Duplex 报「不支持该轮次模式」）。
    /// </summary>
    public string FrontModel { get; set; } = "qwen-audio-4.0-realtime-preview";

    /// <summary>轮次检测。null 表示省略该字段，取服务端默认（实测为 duplex）。</summary>
    public QwenLiveTurnMode? TurnDetectionMode { get; set; } = QwenLiveTurnMode.Duplex;

    /// <summary>任务委派方式（进 <c>session.delegation</c>，必选）。</summary>
    public QwenLiveDelegationMode Delegation { get; set; } = QwenLiveDelegationMode.Client;

    /// <summary>responses 委派的后台模型 ID（如 qwen4-max）；<see cref="Delegation"/> 为 Responses 时必填，本地拦截。</summary>
    public string? ResponsesModel { get; set; }

    /// <summary>输出模态，默认 ["text","audio"]；只留 ["text"] 则不合成前台语音。</summary>
    public IList<string> Modalities { get; set; } = new List<string> { "text", "audio" };

    /// <summary>
    /// 前台音色，必须与 FrontModel 同线：4.0 用 live 音色
    /// （yunshu/xiaoman/wanfeng/qingyou/poxiao/maiya/wulong/xuesong，默认 yunshu），
    /// 3.1 用 <c>_v3.1</c> 合成音色（服务端默认 longanqian_v3.1）。跨线报 Unsupported voice。
    /// </summary>
    public string? Voice { get; set; }

    /// <summary>系统提示词（角色/风格设定）。</summary>
    public string? Instructions { get; set; }

    /// <summary>前台 function call 工具定义（OpenAI tools JSON 数组文本）。</summary>
    public string? ToolsJson { get; set; }

    /// <summary>VAD 灵敏度 [-1.0,1.0]（仅 ServerVad）。</summary>
    public double? VadThreshold { get; set; }

    /// <summary>句末静音判定时长 ms（仅 ServerVad；不设置时下发服务端默认 800）。</summary>
    public int? VadSilenceMs { get; set; }

    /// <summary>
    /// 收尾方式。null（默认）恒为 <see cref="QwenRealtimeFinishMode.FinishAndWait"/>：
    /// 发 <c>session.close</c> 等 <c>session.closed</c>（最终计费秒数在回执里）。
    /// </summary>
    public QwenRealtimeFinishMode? FinishMode { get; set; }

    /// <summary>WebSocket 建连超时。</summary>
    public TimeSpan ConnectTimeout { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>等待 session.created 超时。</summary>
    public TimeSpan StartTimeout { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>等待 session.closed 超时。</summary>
    public TimeSpan StopTimeout { get; set; } = TimeSpan.FromSeconds(10);
}

/// <summary>
/// Qwen-Audio-Live 全双工语音会话（qwen-audio-*-live 专用事件方言）。
///
/// 与 *-realtime 对话面同为 api-ws/v1/realtime 端点，但事件词汇完全不同：
/// 上行 <c>session.input_audio.append</c>、收尾 <c>session.close</c>（回执 <c>session.closed</c>，
/// 携带最终计费秒数）；<c>session.update</c> 必须携带前台模型 <c>session.model</c> 与
/// 任务委派 <c>session.delegation</c>，缺一服务端直接拒绝。
///
/// 真机实测（2026-11-24，默认空间通用域名，与 Ruby/PHP 版同一批验证）：
/// - 前台模型二选一：qwen-audio-4.0-realtime-preview（配 turn_detection.type=duplex）、
///   qwen-audio-3.1-realtime-flash（配 server_vad；发 duplex 报「不支持该轮次模式」）。
/// - delegation.type=none 时会话能建、输入能转写，但模型永不开口——要用 client 或 responses。
/// - 音色跟前台模型走：4.0 用 live 音色（yunshu 默认），3.1 用 _v3.1 合成音色；跨线报 Unsupported voice。
/// - 按会话秒数计费（连接后即计，不足 3 秒按 3 秒），token 账单只出现在 responses 后台事件里。
///
/// <code>
/// await using var live = new QwenLiveConversation(new QwenLiveConversationOptions {
///     FrontModel = "qwen-audio-4.0-realtime-preview", Voice = "yunshu",
/// });
/// live.AssistantTextDelta  += (_, e) => Console.Write(e.Text);
/// live.AssistantAudioChunk += (_, e) => play24k(e.Pcm);
/// await live.ConnectAsync();
/// await live.AppendAudioAsync(pcmFrame);   // 16k PCM，40ms/1280 字节持续喂帧
/// await live.FinishAsync();                // session.close → session.closed（最终计费秒）
/// Console.WriteLine($"计费 {live.Usage?.Seconds}s（按会话秒，最少 3s）");
/// </code>
/// </summary>
public sealed class QwenLiveConversation : IAsyncDisposable
{
    private readonly QwenLiveConversationOptions _options;
    private readonly QwenRealtimeChannel _channel;
    private int _state; // 0=Created 1=Connected 2=Finished/Disposed

    /// <summary>会话就绪（session.created + 已下发 session.update）。参数为服务端 session.id。</summary>
    public event EventHandler<string?>? SessionReady;

    /// <summary>用户语音转写增量（session.input_transcript.delta）。</summary>
    public event EventHandler<QwenLiveDeltaEventArgs>? UserTranscriptDelta;

    /// <summary>前台回复字幕增量（session.output_transcript.delta，流式）。</summary>
    public event EventHandler<QwenLiveDeltaEventArgs>? AssistantTextDelta;

    /// <summary>前台回复语音分片（session.output_audio.delta，24kHz 单声道 16bit PCM）。</summary>
    public event EventHandler<QwenLiveAudioChunkEventArgs>? AssistantAudioChunk;

    /// <summary>任务派发（session.delegation.created）。</summary>
    public event EventHandler<QwenLiveDelegationSummary>? DelegationCreated;

    /// <summary>responses 委派的后台事件转发（response.event）；内层 type 在 <c>e.Type</c>，
    /// 完整帧在 <c>e.Root</c>。后台 token 账单在内层 response.completed 的 usage 里。</summary>
    public event EventHandler<QwenServerEventArgs>? BackendEvent;

    /// <summary>前台函数调用（session.event 内层 item.type=function_call）；结果用 <see cref="SendFunctionCallOutputAsync"/> 回传。</summary>
    public event EventHandler<QwenFunctionCallEventArgs>? FunctionCall;

    /// <summary>累计计费用量刷新（session.usage.updated，会话激活后约每 5s 一次）。</summary>
    public event EventHandler<QwenLiveUsageSummary>? UsageUpdated;

    /// <summary>会话定稿（session.closed）：reason 为 close_requested/expired/content/remote_hangup/connection_lost。</summary>
    public event EventHandler<QwenLiveClosedEventArgs>? Closed;

    /// <summary>无法归类的服务端事件（含 session.input_audio.muted/unmuted 回执与内层非函数事件）。</summary>
    public event EventHandler<QwenServerEventArgs>? RawServerEvent;

    /// <summary>服务端 error 事件或意外断连。</summary>
    public event EventHandler<DashScopeErrorEventArgs>? ErrorOccurred;

    public QwenLiveConversation(QwenLiveConversationOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options;
        DashScopeAuth.EnsureDashScopeUrl(options.Url);
        // 与对话面互斥的方言：非 live 族名在这套报文上会被服务端整批判 Invalid client event。
        if (!ModelRouting.IsQwenAudioLiveModel(options.Model))
        {
            throw new DashScopeException(DashScopeErrorCode.IllegalParam,
                $"{options.Model} 不是 qwen-audio-*-live 模型。" +
                "qwen-audio-*-realtime 请改用 DashScope.Qwen.QwenRealtimeConversation。");
        }
        if (options.Delegation == QwenLiveDelegationMode.Responses
            && string.IsNullOrWhiteSpace(options.ResponsesModel))
        {
            throw new DashScopeException(DashScopeErrorCode.IllegalParam,
                "Delegation.Responses 必须同时给出 ResponsesModel（如 qwen4-max）。");
        }
        _channel = new QwenRealtimeChannel(
            QwenRealtimeConversation.BuildUrl(options.Url, options.Model),
            DashScopeAuth.ResolveApiKey(options.ApiKey),
            options.WorkspaceId,
            options.ConnectTimeout)
        {
            OnServerEvent = HandleServerEvent,
            OnFault = args => ErrorOccurred?.Invoke(this, args),
        };
    }

    /// <summary>服务端会话 ID（sess_xxx）。</summary>
    public string? SessionId => _channel.SessionId;

    /// <summary>最近一次用量（session.usage.updated 的瞬时值 / session.closed 的最终值）。</summary>
    public QwenLiveUsageSummary? Usage { get; private set; }

    /// <summary>live 方言收尾恒为「发 session.close 等 session.closed」，<see cref="QwenLiveConversationOptions.FinishMode"/> 可覆盖。</summary>
    public QwenRealtimeFinishMode FinishMode
        => _options.FinishMode ?? QwenRealtimeFinishMode.FinishAndWait;

    /// <summary>连接、等待 session.created 并下发 session.update（含前台模型与 delegation，必选）。</summary>
    public Task ConnectAsync(CancellationToken ct = default)
    {
        if (Interlocked.CompareExchange(ref _state, 1, 0) != 0)
        {
            throw new DashScopeException(DashScopeErrorCode.StateInvalid, "会话已建立或已释放。");
        }
        return ConnectCoreAsync(ct);
    }

    private async Task ConnectCoreAsync(CancellationToken ct)
    {
        try
        {
            await _channel.ConnectAsync(BuildSessionUpdate(_options), _options.StartTimeout, ct)
                .ConfigureAwait(false);
        }
        catch
        {
            Interlocked.Exchange(ref _state, 0);
            throw;
        }
        SessionReady?.Invoke(this, _channel.SessionId);
    }

    /// <summary>上行一帧音频（原始 PCM 字节，base64 后以 <c>session.input_audio.append</c> 发送）。
    /// 16kHz 单声道 16bit，建议 40ms/1280 字节持续喂帧维持 duplex 时间线；
    /// 送完文件尾补约 1s 静音帮助判尾。</summary>
    public Task AppendAudioAsync(ReadOnlyMemory<byte> pcm, CancellationToken ct = default)
    {
        var frame = QwenEventFrames.Build("session.input_audio.append", w =>
            w.WriteString("audio", Convert.ToBase64String(pcm.Span)));
        return _channel.SendRawEventAsync(frame, ct);
    }

    /// <summary>临时静音上行（服务端回 session.input_audio.muted 回执）。</summary>
    public Task MuteInputAsync(CancellationToken ct = default)
        => _channel.SendRawEventAsync(QwenEventFrames.Simple("session.input_audio.mute"), ct);

    /// <summary>恢复上行（服务端回 session.input_audio.unmuted 回执）。</summary>
    public Task UnmuteInputAsync(CancellationToken ct = default)
        => _channel.SendRawEventAsync(QwenEventFrames.Simple("session.input_audio.unmute"), ct);

    /// <summary>用户文本经 <c>session.item.create</c> 写入。真机实测：文本项服务端接受但
    /// 不触发前台语音回复——需要开口的场景请上行音频；回传前台函数结果请用
    /// <see cref="SendFunctionCallOutputAsync"/>。</summary>
    public Task SendUserTextAsync(string text, CancellationToken ct = default)
        => SendItemAsync(new JsonObject
        {
            ["role"] = "user",
            ["type"] = "message",
            ["content"] = new JsonArray(new JsonObject
            {
                ["type"] = "input_text",
                ["text"] = text,
            }),
        }, ct);

    /// <summary>向会话插入条目（session.item.create，live 方言事件名与对话面 conversation.item.create 不同）。</summary>
    public Task SendItemAsync(JsonObject item, CancellationToken ct = default)
    {
        var frame = QwenEventFrames.Build("session.item.create", w =>
        {
            w.WritePropertyName("item");
            w.WriteRawValue(item.ToJsonString());
        });
        return _channel.SendRawEventAsync(frame, ct);
    }

    /// <summary>前台函数结果回传（<see cref="FunctionCall"/> 收到后回，type=function_call_output 条目）。</summary>
    public Task SendFunctionCallOutputAsync(string callId, string outputJson, CancellationToken ct = default)
    {
        var item = new JsonObject
        {
            ["type"] = "function_call_output",
            ["call_id"] = callId,
            ["output"] = outputJson,
        };
        return SendItemAsync(item, ct);
    }

    /// <summary>client 委派·进度回传（session.thinking.append）；delegationId 取自 <see cref="DelegationCreated"/>。</summary>
    public Task SendThinkingAsync(string delegationId, string content,
        long? startMs = null, long? endMs = null, CancellationToken ct = default)
        => AppendWithDelegationAsync("session.thinking.append", delegationId, content, startMs, endMs, ct);

    /// <summary>client 委派·追问回传（session.instruction.append；回执为 session.instructions.appended）。</summary>
    public Task SendInstructionAsync(string delegationId, string content,
        long? startMs = null, long? endMs = null, CancellationToken ct = default)
        => AppendWithDelegationAsync("session.instruction.append", delegationId, content, startMs, endMs, ct);

    /// <summary>client 委派·结果回传（session.commentary.append）。errorMessage 非空时按 error 结构上报失败。</summary>
    public Task SendCommentaryAsync(string? delegationId = null, string? content = null,
        string? errorMessage = null, long? startMs = null, long? endMs = null, CancellationToken ct = default)
    {
        var frame = QwenEventFrames.Build("session.commentary.append", w =>
        {
            JsonBuilder.Str(w, "delegation_id", delegationId);
            JsonBuilder.Str(w, "content", content);
            JsonBuilder.Num(w, "start_ms", startMs);
            JsonBuilder.Num(w, "end_ms", endMs);
            if (errorMessage is not null)
            {
                w.WriteStartObject("error");
                w.WriteString("message", errorMessage);
                w.WriteEndObject();
            }
        });
        return _channel.SendRawEventAsync(frame, ct);
    }

    /// <summary>responses 委派：后台输入项（response.item.create）；后台事件从 <see cref="BackendEvent"/> 读。</summary>
    public Task AppendBackendItemAsync(JsonObject item, CancellationToken ct = default)
    {
        var frame = QwenEventFrames.Build("response.item.create", w =>
        {
            w.WritePropertyName("item");
            w.WriteRawValue(item.ToJsonString());
        });
        return _channel.SendRawEventAsync(frame, ct);
    }

    /// <summary>responses 委派：启动后台生成（response.create）。</summary>
    public Task CreateBackendResponseAsync(JsonObject? responseOptions = null, CancellationToken ct = default)
    {
        var frame = responseOptions is null
            ? QwenEventFrames.Simple("response.create")
            : QwenEventFrames.Build("response.create", w =>
            {
                w.WritePropertyName("response");
                w.WriteRawValue(responseOptions.ToJsonString());
            });
        return _channel.SendRawEventAsync(frame, ct);
    }

    /// <summary>透传任意事件帧（逃生通道）。</summary>
    public Task SendRawEventAsync(string frameJson, CancellationToken ct = default)
        => _channel.SendRawEventAsync(frameJson, ct);

    /// <summary>
    /// 收尾：发 <c>session.close</c>，等回执 <c>session.closed</c>（最终计费秒数在其报文里），
    /// 然后断开。实测服务端发完 session.closed 不会及时关 TCP，通道收到回执即本端主动断连。
    /// </summary>
    public async Task FinishAsync(CancellationToken ct = default)
    {
        if (_state == 2) return;
        await _channel
            .FinishAsync(QwenEventFrames.Simple("session.close"), FinishMode, _options.StopTimeout, ct)
            .ConfigureAwait(false);
        Interlocked.Exchange(ref _state, 2);
    }

    /// <summary>立即断开（不发协议帧，丢弃在途结果）。</summary>
    public Task AbortAsync() => _channel.AbortAsync();

    /// <summary>
    /// live 方言的 session.update：session.model（前台模型）与 session.delegation 为必选，
    /// 缺一服务端直接拒绝（实测报 session.model must be a nonempty string /
    /// session.delegation must be an object）。
    /// </summary>
    internal static string? BuildSessionUpdate(QwenLiveConversationOptions o)
    {
        return QwenEventFrames.Build("session.update", w =>
        {
            w.WriteStartObject("session");
            w.WriteString("model", o.FrontModel);
            JsonBuilder.StrArray(w, "modalities", o.Modalities);
            JsonBuilder.Str(w, "voice", o.Voice);
            JsonBuilder.Str(w, "instructions", o.Instructions);
            JsonBuilder.Raw(w, "tools", o.ToolsJson);
            switch (o.TurnDetectionMode)
            {
                case null:
                    break; // 省略字段，取服务端默认（实测 duplex）
                case QwenLiveTurnMode.ServerVad:
                    w.WriteStartObject("turn_detection");
                    w.WriteString("type", "server_vad");
                    JsonBuilder.Real(w, "threshold", o.VadThreshold);
                    JsonBuilder.Num(w, "silence_duration_ms", o.VadSilenceMs ?? 800);
                    w.WriteEndObject();
                    break;
                default:
                    w.WriteStartObject("turn_detection");
                    w.WriteString("type", "duplex");
                    w.WriteEndObject();
                    break;
            }
            w.WriteStartObject("delegation");
            w.WriteString("type", o.Delegation switch
            {
                QwenLiveDelegationMode.Responses => "responses",
                QwenLiveDelegationMode.None => "none",
                _ => "client",
            });
            if (o.Delegation == QwenLiveDelegationMode.Responses)
            {
                w.WriteStartObject("responses");
                w.WriteString("model", o.ResponsesModel ?? string.Empty);
                w.WriteEndObject();
            }
            w.WriteEndObject();
            w.WriteEndObject();
        });
    }

    private async Task AppendWithDelegationAsync(
        string type, string delegationId, string content,
        long? startMs, long? endMs, CancellationToken ct)
    {
        var frame = QwenEventFrames.Build(type, w =>
        {
            w.WriteString("delegation_id", delegationId);
            w.WriteString("content", content);
            JsonBuilder.Num(w, "start_ms", startMs);
            JsonBuilder.Num(w, "end_ms", endMs);
        });
        await _channel.SendRawEventAsync(frame, ct).ConfigureAwait(false);
    }

    private void HandleServerEvent(string? type, JsonObject root)
    {
        switch (type)
        {
            case "session.input_audio.muted":
            case "session.input_audio.unmuted":
                RawServerEvent?.Invoke(this, new QwenServerEventArgs(type, root));
                return;

            case "session.input_transcript.delta":
                UserTranscriptDelta?.Invoke(this, new QwenLiveDeltaEventArgs(
                    root.Prop("delta").AsString() ?? string.Empty,
                    root.Prop("start_ms").AsLong(), root.Prop("end_ms").AsLong()));
                return;

            case "session.output_transcript.delta":
                AssistantTextDelta?.Invoke(this, new QwenLiveDeltaEventArgs(
                    root.Prop("delta").AsString() ?? string.Empty,
                    root.Prop("start_ms").AsLong(), root.Prop("end_ms").AsLong()));
                return;

            case "session.output_audio.delta":
            {
                var b64 = root.Prop("delta").AsString();
                if (!string.IsNullOrEmpty(b64))
                {
                    AssistantAudioChunk?.Invoke(this, new QwenLiveAudioChunkEventArgs(
                        Convert.FromBase64String(b64),
                        root.Prop("start_ms").AsLong(), root.Prop("end_ms").AsLong()));
                }
                return;
            }

            case "session.delegation.created":
                DelegationCreated?.Invoke(this, new QwenLiveDelegationSummary
                {
                    DelegationId = root.Prop("delegation_id").AsString(),
                    TaskId = root.Prop("task_id").AsString(),
                    Summary = root.Prop("summary").AsString(),
                    OffsetMs = root.Prop("offset_ms").AsLong(),
                    Context = root.Prop("context") as JsonObject,
                });
                return;

            case "session.event":
                HandleFrontendEvent(root);
                return;

            case "response.event":
            {
                var inner = root.Prop("event");
                // 后台模型 token 账单随内层 response.completed 返回，从 Root 自行读取。
                BackendEvent?.Invoke(this, new QwenServerEventArgs(
                    inner.Prop("type").AsString(), root));
                return;
            }

            case "session.usage.updated":
            {
                Usage = new QwenLiveUsageSummary
                {
                    Seconds = root.Prop("usage").Prop("seconds").AsDouble(),
                    ContextUsageRatio = root.Prop("context_window").Prop("usage_ratio").AsDouble(),
                };
                UsageUpdated?.Invoke(this, Usage);
                return;
            }

            case "session.closed":
            {
                // 最终计费定稿；上下文占比保留上一次刷新值。
                Usage = new QwenLiveUsageSummary
                {
                    Seconds = root.Prop("usage").Prop("seconds").AsDouble(),
                    ContextUsageRatio = Usage?.ContextUsageRatio,
                };
                Closed?.Invoke(this, new QwenLiveClosedEventArgs(
                    root.Prop("reason").AsString() ?? string.Empty, Usage));
                return;
            }

            case "error":
            {
                var err = root.Prop("error");
                ErrorOccurred?.Invoke(this, new DashScopeErrorEventArgs
                {
                    Code = DashScopeErrorCode.ServerError,
                    ServerErrorCode = err.Prop("code").AsString(),
                    ServerErrorMessage = err.Prop("message").AsString(),
                    TaskId = SessionId,
                });
                return;
            }
        }
        RawServerEvent?.Invoke(this, new QwenServerEventArgs(type, root));
    }

    private void HandleFrontendEvent(JsonObject root)
    {
        var item = root.Prop("event").Prop("item");
        if (item.Prop("type").AsString() == "function_call")
        {
            FunctionCall?.Invoke(this, new QwenFunctionCallEventArgs(
                item.Prop("call_id").AsString() ?? string.Empty,
                item.Prop("name").AsString(),
                item.Prop("arguments").AsString()));
        }
        else
        {
            RawServerEvent?.Invoke(this, new QwenServerEventArgs(
                "session.event:" + root.Prop("event").Prop("type").AsString(), root));
        }
    }

    public async ValueTask DisposeAsync()
    {
        Interlocked.Exchange(ref _state, 2);
        await _channel.DisposeAsync().ConfigureAwait(false);
    }
}

/// <summary>Live 增量事件参数（用户转写 / 前台字幕通用）。</summary>
public sealed class QwenLiveDeltaEventArgs : EventArgs
{
    public QwenLiveDeltaEventArgs(string text, long? startMs, long? endMs)
    {
        Text = text;
        StartMs = startMs;
        EndMs = endMs;
    }

    /// <summary>增量文本，按序拼接即完整字幕。</summary>
    public string Text { get; }

    /// <summary>报文 start_ms（相对会话时间线，毫秒）。</summary>
    public long? StartMs { get; }

    public long? EndMs { get; }
}

/// <summary>Live 前台语音分片事件参数。</summary>
public sealed class QwenLiveAudioChunkEventArgs : EventArgs
{
    public QwenLiveAudioChunkEventArgs(byte[] pcm, long? startMs, long? endMs)
    {
        Pcm = pcm;
        StartMs = startMs;
        EndMs = endMs;
    }

    /// <summary>24kHz 单声道 16bit 小端 PCM 分片（无 WAV 头）。</summary>
    public byte[] Pcm { get; }

    public long? StartMs { get; }

    public long? EndMs { get; }
}

/// <summary>session.delegation.created 的任务派发摘要。</summary>
public sealed class QwenLiveDelegationSummary
{
    public string? DelegationId { get; init; }

    public string? TaskId { get; init; }

    /// <summary>任务摘要文本。</summary>
    public string? Summary { get; init; }

    public long? OffsetMs { get; init; }

    /// <summary>上下文对象（形态由服务端决定，原样透出）。</summary>
    public JsonObject? Context { get; init; }
}

/// <summary>计费用量：session.usage.updated 的瞬时值与 session.closed 的最终定稿。</summary>
public sealed class QwenLiveUsageSummary
{
    /// <summary>累计会话秒（按秒计费，不足 3 秒按 3 秒）。</summary>
    public double? Seconds { get; init; }

    /// <summary>上下文窗口占用比（context_window.usage_ratio，可能不下发）。</summary>
    public double? ContextUsageRatio { get; init; }

    public override string ToString()
        => Seconds is { } s
            ? $"{s:0.##}s" + (ContextUsageRatio is { } r ? $"（上下文占用 {r:0.##}）" : "")
            : "—";
}

/// <summary>session.closed 定稿事件参数。</summary>
public sealed class QwenLiveClosedEventArgs : EventArgs
{
    public QwenLiveClosedEventArgs(string reason, QwenLiveUsageSummary? usage)
    {
        Reason = reason;
        Usage = usage;
    }

    /// <summary>close_requested / expired / content / remote_hangup / connection_lost。</summary>
    public string Reason { get; }

    /// <summary>最终计费（同 <see cref="QwenLiveConversation.Usage"/>）。</summary>
    public QwenLiveUsageSummary? Usage { get; }
}
