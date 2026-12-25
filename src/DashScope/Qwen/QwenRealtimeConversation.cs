// Copyright (c) Alibaba, Inc. and its affiliates.
using System.Text.Json;
using System.Text.Json.Nodes;
using DashScope.Internal;

namespace DashScope.Qwen;

/// <summary>轮次检测（VAD）模式。</summary>
public enum QwenTurnDetectionMode
{
    /// <summary>服务端 VAD 自动断句（双工，默认）。</summary>
    ServerVad,
    /// <summary>smart_turn 模式（部分模型支持）。</summary>
    SmartTurn,
    /// <summary>按住说话（push-to-talk）：下发 turn_detection=null，由客户端 commit + response.create 控制轮次。</summary>
    PushToTalk,
}

/// <summary>一轮应答结束（response.done）摘要。</summary>
public sealed class QwenResponseSummary
{
    /// <summary>response.status，如 completed / failed / incomplete。</summary>
    public string? Status { get; init; }

    /// <summary>
    /// <see cref="Status"/> 非 completed 时的可读原因（取自 response 的 status_details /
    /// error / incomplete_details，形如 <c>type=server_busy; message=...</c>）；正常收尾为 null。
    /// </summary>
    public string? FailureReason { get; init; }

    /// <summary>本轮输出 token 总量（对话模式为每轮值，需累加）。</summary>
    public int? TotalTokens { get; init; }

    public int? InputTokens { get; init; }

    public int? OutputTokens { get; init; }

    public int? AudioInputTokens { get; init; }

    public int? AudioOutputTokens { get; init; }
}

/// <summary><see cref="QwenRealtimeConversation"/> 配置。</summary>
public sealed class QwenRealtimeConversationOptions
{
    /// <summary>百炼 API Key（sk-xxx）。未设置时读取环境变量 DASHSCOPE_API_KEY。</summary>
    public string? ApiKey { get; set; }

    /// <summary>Realtime 端点（model 会自动以查询参数拼接）。</summary>
    public string Url { get; set; } = "wss://dashscope.aliyuncs.com/api-ws/v1/realtime";

    /// <summary>业务空间 ID（X-DashScope-WorkSpace 头），可选。</summary>
    public string? WorkspaceId { get; set; }

    /// <summary>对话模型，如 qwen-audio-3.1-realtime-plus。经 URL query 下发，不进 session。</summary>
    public string Model { get; set; } = "qwen-audio-3.1-realtime-plus";

    /// <summary>输出模态，默认 ["text","audio"]；只留 ["text"] 则不合成语音。</summary>
    public IList<string> Modalities { get; set; } = new List<string> { "text", "audio" };

    /// <summary>
    /// TTS 音色（仅输出模态含 audio 时生效）。Realtime 用的是另一张音色表
    /// （longan* / *_v3.1 / daniel 等），<c>Cherry</c> 之类不在表内，会被服务端判
    /// <c>invalid_value</c>。null 用服务端默认。
    /// </summary>
    public string? Voice { get; set; }

    /// <summary>情感语音（DashScope 扩展字段）。</summary>
    public bool? EnableSpeechEmotion { get; set; }

    /// <summary>系统提示词（角色/风格设定）。</summary>
    public string? Instructions { get; set; }

    /// <summary>多轮历史 QA 轮数（1~50）。</summary>
    public int? MaxHistoryTurns { get; set; }

    /// <summary>function call 工具定义（OpenAI tools JSON 数组文本）。</summary>
    public string? ToolsJson { get; set; }

    /// <summary>轮次检测模式。</summary>
    public QwenTurnDetectionMode TurnDetectionMode { get; set; } = QwenTurnDetectionMode.ServerVad;

    /// <summary>VAD 灵敏度 [-1.0,1.0]（仅 ServerVad）。</summary>
    public double? VadThreshold { get; set; }

    /// <summary>句末静音判定时长 ms [200,6000]（仅 ServerVad，默认 800）。</summary>
    public int? VadSilenceMs { get; set; }

    /// <summary>
    /// 收尾方式。null（默认）按模型名自动判定，见 <see cref="ModelRouting.GetRealtimeFinishMode"/>。
    /// </summary>
    public QwenRealtimeFinishMode? FinishMode { get; set; }

    /// <summary>WebSocket 建连超时。</summary>
    public TimeSpan ConnectTimeout { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>等待 session.created 超时。</summary>
    public TimeSpan StartTimeout { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>等待 session.finished 超时。</summary>
    public TimeSpan StopTimeout { get; set; } = TimeSpan.FromSeconds(10);
}

/// <summary>
/// Qwen 音频实时对话（OpenAI Realtime 风格 WebSocket 协议）。
/// 上行 16kHz 单声道 16bit PCM（base64 内嵌 JSON 帧），下行应答音频为 24kHz 单声道 16bit PCM。
///
/// <code>
/// using var chat = new QwenRealtimeConversation(new QwenRealtimeConversationOptions { ApiKey = "sk-..." });
/// chat.UserTranscriptCompleted += (_, e) => Console.WriteLine($"[我] {e.Text}");
/// chat.AssistantTextDelta += (_, e) => Console.Write(e.Delta);
/// chat.AssistantAudioChunk += (_, e) => play(e.Pcm);
/// await chat.ConnectAsync();
/// await chat.AppendAudioAsync(pcmFrame); // 持续推流，服务端 VAD 自动分轮
/// await chat.FinishAsync();
/// </code>
/// </summary>
public sealed class QwenRealtimeConversation : IAsyncDisposable
{
    private readonly QwenRealtimeConversationOptions _options;
    private readonly QwenRealtimeChannel _channel;
    private int _state; // 0=Created 1=Connected 2=Finished/Disposed

    /// <summary>会话就绪（session.created + 已下发 session.update）。参数为服务端 session.id。</summary>
    public event EventHandler<string?>? SessionReady;

    /// <summary>服务端 VAD 检测到用户开始说话（可用于打断播报）。</summary>
    public event EventHandler<QwenSpeechEventArgs>? UserSpeechStarted;

    /// <summary>服务端 VAD 检测到用户说完。</summary>
    public event EventHandler<QwenSpeechEventArgs>? UserSpeechStopped;

    /// <summary>用户语音识别中间结果（文本在持续修正；协议增量在 stash 字段，已自动兜底取 text）。</summary>
    public event EventHandler<QwenTranscriptEventArgs>? UserTranscriptUpdated;

    /// <summary>用户一句语音识别完成（transcript 为最终文本）。</summary>
    public event EventHandler<QwenTranscriptEventArgs>? UserTranscriptCompleted;

    /// <summary>模型应答文本增量。</summary>
    public event EventHandler<QwenTextDeltaEventArgs>? AssistantTextDelta;

    /// <summary>模型应答文本完成（全文）。</summary>
    public event EventHandler<QwenTranscriptEventArgs>? AssistantTextCompleted;

    /// <summary>模型应答音频分片（24kHz 单声道 16bit PCM）。首个分片即视为播报开始。</summary>
    public event EventHandler<QwenAudioChunkEventArgs>? AssistantAudioChunk;

    /// <summary>本轮应答音频下发完毕（response.audio.done）。等它再结束，否则丢音频。</summary>
    public event EventHandler? AssistantAudioCompleted;

    /// <summary>模型请求调用工具（response.output 中 type=function_call 的条目）。</summary>
    public event EventHandler<QwenFunctionCallEventArgs>? FunctionCallReceived;

    /// <summary>一轮应答整体结束（response.done，含用量）。</summary>
    public event EventHandler<QwenResponseSummary>? ResponseCompleted;

    /// <summary>无法归类的服务端事件（含 function_call 原文、rate_limits.updated 等）。</summary>
    public event EventHandler<QwenServerEventArgs>? RawServerEvent;

    /// <summary>服务端 error 事件。</summary>
    public event EventHandler<DashScopeErrorEventArgs>? ErrorOccurred;

    public QwenRealtimeConversation(QwenRealtimeConversationOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options;
        DashScopeAuth.EnsureDashScopeUrl(options.Url);
        // qwen-audio-*-live 是第三套事件方言（session.input_audio.append / session.close），
        // 报文与本页协议互不通用；名字传错面必被服务端拒，本地先拦下并指路。
        if (ModelRouting.IsQwenAudioLiveModel(options.Model))
        {
            throw new DashScopeException(DashScopeErrorCode.IllegalParam,
                $"{options.Model} 属于 Live 全双工方言（session.input_audio.append / session.close），" +
                "请改用 DashScope.Qwen.QwenLiveConversation。");
        }
        _channel = new QwenRealtimeChannel(
            BuildUrl(options.Url, options.Model),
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

    /// <summary>连接、等待 session.created 并下发 session.update。</summary>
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

    /// <summary>上行一帧音频（原始 PCM 字节，内部 base64 后以 input_audio_buffer.append 发送）。
    /// 建议 20ms/帧（16k 单声道 16bit = 640 字节）实时节奏推流，整场会话持续推、跨轮不断流。
    /// 送文件尾请补 ~1000ms 静音帧，否则服务端 VAD 不判尾。</summary>
    public Task AppendAudioAsync(ReadOnlyMemory<byte> pcm, CancellationToken ct = default)
    {
        var frame = QwenEventFrames.Build("input_audio_buffer.append", w =>
            w.WriteString("audio", Convert.ToBase64String(pcm.Span)));
        return _channel.SendRawEventAsync(frame, ct);
    }

    /// <summary>push-to-talk：提交当前输入缓冲（input_audio_buffer.commit）。双工模式无需调用。</summary>
    public Task CommitAudioAsync(CancellationToken ct = default)
        => _channel.SendRawEventAsync(QwenEventFrames.Simple("input_audio_buffer.commit"), ct);

    /// <summary>push-to-talk：触发模型应答（response.create），以 ResponseCompleted 判本轮结束。</summary>
    public Task CreateResponseAsync(JsonObject? responseOptions = null, CancellationToken ct = default)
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

    /// <summary>向会话插入条目（conversation.item.create，如 function_call_output 回传）。</summary>
    public Task SendItemAsync(JsonObject item, CancellationToken ct = default)
    {
        var frame = QwenEventFrames.Build("conversation.item.create", w =>
        {
            w.WritePropertyName("item");
            w.WriteRawValue(item.ToJsonString());
        });
        return _channel.SendRawEventAsync(frame, ct);
    }

    /// <summary>便捷方法：回传工具调用结果（function_call_output 条目）。</summary>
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

    /// <summary>透传任意事件帧（逃生通道）。</summary>
    public Task SendRawEventAsync(string frameJson, CancellationToken ct = default)
        => _channel.SendRawEventAsync(frameJson, ct);

    /// <summary>
    /// 优雅收尾：按 <see cref="QwenRealtimeConversationOptions.FinishMode"/>（默认按模型名判定）
    /// 发送 <c>session.finish</c> 并决定是否等待 <c>session.finished</c>，然后断开。
    /// </summary>
    public async Task FinishAsync(CancellationToken ct = default)
    {
        if (_state == 2) return;
        await _channel
            .FinishAsync(QwenEventFrames.Simple("session.finish"), FinishMode, _options.StopTimeout, ct)
            .ConfigureAwait(false);
        Interlocked.Exchange(ref _state, 2);
    }

    /// <summary>本次会话实际使用的收尾方式。</summary>
    public QwenRealtimeFinishMode FinishMode
        => _options.FinishMode ?? ModelRouting.GetRealtimeFinishMode(_options.Model);

    /// <summary>立即断开（不发协议帧，丢弃在途结果）。</summary>
    public Task AbortAsync() => _channel.AbortAsync();

    private void HandleServerEvent(string? type, JsonObject root)
    {
        switch (type)
        {
            case "session.updated":
                break;

            case "input_audio_buffer.speech_started":
                UserSpeechStarted?.Invoke(this, new QwenSpeechEventArgs(
                    root.Prop("audio_start_ms").AsLong() ?? 0,
                    root.Prop("item_id").AsString()));
                return;

            case "input_audio_buffer.speech_stopped":
                UserSpeechStopped?.Invoke(this, new QwenSpeechEventArgs(
                    root.Prop("audio_end_ms").AsLong() ?? 0,
                    root.Prop("item_id").AsString()));
                return;

            // 用户语音识别：中间结果。⚠️ 协议怪癖：增量文本常在 stash 字段而非 text
            case "conversation.item.input_audio_transcription.delta":
            case "conversation.item.input_audio_transcription.text":
            {
                var text = root.Prop("text").AsString();
                var stash = root.Prop("stash").AsString();
                var display = string.IsNullOrEmpty(text) ? stash ?? string.Empty : text;
                UserTranscriptUpdated?.Invoke(this, new QwenTranscriptEventArgs(
                    display, root.Prop("item_id").AsString()));
                return;
            }

            case "conversation.item.input_audio_transcription.completed":
                UserTranscriptCompleted?.Invoke(this, new QwenTranscriptEventArgs(
                    root.Prop("transcript").AsString() ?? string.Empty,
                    root.Prop("item_id").AsString()));
                return;

            // 模型应答文本
            case "response.audio_transcript.delta":
            case "response.text.delta":
                AssistantTextDelta?.Invoke(this, new QwenTextDeltaEventArgs(
                    root.Prop("delta").AsString() ?? string.Empty,
                    root.Prop("item_id").AsString()));
                return;

            case "response.audio_transcript.text":
            case "response.text.text":
                AssistantTextDelta?.Invoke(this, new QwenTextDeltaEventArgs(
                    root.Prop("text").AsString() ?? string.Empty,
                    root.Prop("item_id").AsString()));
                return;

            case "response.audio_transcript.done":
            case "response.text.done":
                AssistantTextCompleted?.Invoke(this, new QwenTranscriptEventArgs(
                    root.Prop("transcript").AsString()
                        ?? root.Prop("text").AsString()
                        ?? string.Empty,
                    root.Prop("item_id").AsString()));
                return;

            // 模型应答音频（base64 内嵌，24k 单声道 16bit PCM）
            case "response.audio.delta":
            {
                var b64 = root.Prop("delta").AsString();
                if (!string.IsNullOrEmpty(b64))
                {
                    AssistantAudioChunk?.Invoke(this,
                        new QwenAudioChunkEventArgs(Convert.FromBase64String(b64)));
                }
                return;
            }

            case "response.audio.done":
                AssistantAudioCompleted?.Invoke(this, EventArgs.Empty);
                return;

            case "response.done":
                HandleResponseDone(root);
                return;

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

    private void HandleResponseDone(JsonObject root)
    {
        var response = root.Prop("response");
        var usage = response.Prop("usage");

        // 若 output 中含 function_call 条目，表示服务端在等待工具结果
        if (response.Prop("output") is JsonArray output)
        {
            foreach (var item in output)
            {
                if (item.Prop("type").AsString() == "function_call")
                {
                    FunctionCallReceived?.Invoke(this, new QwenFunctionCallEventArgs(
                        item.Prop("call_id").AsString() ?? string.Empty,
                        item.Prop("name").AsString(),
                        item.Prop("arguments").AsString()));
                }
            }
        }

        ResponseCompleted?.Invoke(this, new QwenResponseSummary
        {
            Status = response.Prop("status").AsString(),
            FailureReason = QwenEventFrames.FailureReason(response),
            TotalTokens = usage.Prop("total_tokens").AsInt(),
            InputTokens = usage.Prop("input_tokens").AsInt(),
            OutputTokens = usage.Prop("output_tokens").AsInt(),
            AudioInputTokens = usage.Prop("input_tokens_details").Prop("audio_tokens").AsInt(),
            AudioOutputTokens = usage.Prop("output_tokens_details").Prop("audio_tokens").AsInt(),
        });
    }

    internal static Uri BuildUrl(string baseUrl, string model)
    {
        var sep = baseUrl.Contains('?', StringComparison.Ordinal) ? "&" : "?";
        return new Uri($"{baseUrl}{sep}model={Uri.EscapeDataString(model)}");
    }

    internal static string? BuildSessionUpdate(QwenRealtimeConversationOptions o)
    {
        var turn = new Action<Utf8JsonWriter>(w =>
        {
            switch (o.TurnDetectionMode)
            {
                case QwenTurnDetectionMode.PushToTalk:
                    // 显式 null → push-to-talk（协议三态，不能省略字段）
                    w.WriteNull("turn_detection");
                    break;
                case QwenTurnDetectionMode.SmartTurn:
                    w.WriteStartObject("turn_detection");
                    w.WriteString("type", "smart_turn");
                    w.WriteEndObject();
                    break;
                default:
                    w.WriteStartObject("turn_detection");
                    w.WriteString("type", "server_vad");
                    JsonBuilder.Real(w, "threshold", o.VadThreshold);
                    JsonBuilder.Num(w, "silence_duration_ms", o.VadSilenceMs ?? 800);
                    w.WriteEndObject();
                    break;
            }
        });

        return QwenEventFrames.Build("session.update", w =>
        {
            w.WriteStartObject("session");
            JsonBuilder.StrArray(w, "modalities", o.Modalities);
            JsonBuilder.Str(w, "voice", o.Voice);
            JsonBuilder.Bool(w, "enable_speech_emotion", o.EnableSpeechEmotion);
            JsonBuilder.Str(w, "instructions", o.Instructions);
            JsonBuilder.Num(w, "max_history_turns", o.MaxHistoryTurns);
            JsonBuilder.Raw(w, "tools", o.ToolsJson);
            turn(w);
            w.WriteEndObject();
        });
    }

    public async ValueTask DisposeAsync()
    {
        Interlocked.Exchange(ref _state, 2);
        await _channel.DisposeAsync().ConfigureAwait(false);
    }
}

/// <summary>VAD 事件参数。</summary>
public sealed class QwenSpeechEventArgs : EventArgs
{
    public QwenSpeechEventArgs(long audioMs, string? itemId)
    {
        AudioMs = audioMs;
        ItemId = itemId;
    }

    /// <summary>相对本次输入的毫秒位置。</summary>
    public long AudioMs { get; }

    /// <summary>本轮输入条目 ID（转写事件以同一 item_id 关联）。</summary>
    public string? ItemId { get; }
}

/// <summary>转写文本事件参数。</summary>
public sealed class QwenTranscriptEventArgs : EventArgs
{
    public QwenTranscriptEventArgs(string text, string? itemId)
    {
        Text = text;
        ItemId = itemId;
    }

    /// <summary>文本（中间结果为当前累计值，完成事件为最终全文）。</summary>
    public string Text { get; }

    public string? ItemId { get; }
}

/// <summary>应答文本增量事件参数。</summary>
public sealed class QwenTextDeltaEventArgs : EventArgs
{
    public QwenTextDeltaEventArgs(string delta, string? itemId)
    {
        Delta = delta;
        ItemId = itemId;
    }

    /// <summary>增量文本，按序拼接即完整应答。</summary>
    public string Delta { get; }

    public string? ItemId { get; }
}

/// <summary>应答音频分片事件参数。</summary>
public sealed class QwenAudioChunkEventArgs : EventArgs
{
    public QwenAudioChunkEventArgs(byte[] pcm) => Pcm = pcm;

    /// <summary>24kHz 单声道 16bit 小端 PCM 分片。</summary>
    public byte[] Pcm { get; }
}

/// <summary>function call 请求事件参数。</summary>
public sealed class QwenFunctionCallEventArgs : EventArgs
{
    public QwenFunctionCallEventArgs(string callId, string? name, string? argumentsJson)
    {
        CallId = callId;
        Name = name;
        ArgumentsJson = argumentsJson;
    }

    /// <summary>回传结果时须原样携带的 call_id。</summary>
    public string CallId { get; }

    public string? Name { get; }

    /// <summary>参数 JSON 文本。</summary>
    public string? ArgumentsJson { get; }
}

/// <summary>未归类服务端事件参数。</summary>
public sealed class QwenServerEventArgs : EventArgs
{
    public QwenServerEventArgs(string? type, JsonObject root)
    {
        Type = type;
        Root = root;
    }

    public string? Type { get; }

    public JsonObject Root { get; }
}
