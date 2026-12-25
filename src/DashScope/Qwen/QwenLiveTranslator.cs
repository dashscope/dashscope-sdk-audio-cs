// Copyright (c) Alibaba, Inc. and its affiliates.
using System.Text.Json.Nodes;
using DashScope.Internal;

namespace DashScope.Qwen;

/// <summary><see cref="QwenLiveTranslator"/> 配置。</summary>
public sealed class QwenLiveTranslateOptions
{
    /// <summary>百炼 API Key（sk-xxx）。未设置时读取环境变量 DASHSCOPE_API_KEY。</summary>
    public string? ApiKey { get; set; }

    /// <summary>Realtime 端点（model 会自动以查询参数拼接）。</summary>
    public string Url { get; set; } = "wss://dashscope.aliyuncs.com/api-ws/v1/realtime";

    /// <summary>业务空间 ID（X-DashScope-WorkSpace 头），可选。</summary>
    public string? WorkspaceId { get; set; }

    /// <summary>翻译模型，如 qwen3.5-livetranslate-flash-realtime。经 URL query 下发。</summary>
    public string Model { get; set; } = "qwen3.5-livetranslate-flash-realtime";

    /// <summary>输出模态，默认 ["text","audio"]；只留 ["text"] 则不合成译文语音。</summary>
    public IList<string> Modalities { get; set; } = new List<string> { "text", "audio" };

    /// <summary>译文音色（仅输出含 audio 时生效）。null 用服务端默认。</summary>
    public string? Voice { get; set; }

    /// <summary>声音复刻开关（仅输出含 audio 时生效）。</summary>
    public bool? EnableVoiceClone { get; set; }

    /// <summary>复刻频率：once=会话开始复刻一次；always=实时逐句复刻；never=用已复刻音色 ID。</summary>
    public string VoiceCloneFrequency { get; set; } = "once";

    /// <summary>上行采样率（16000 或 8000），显式写入 session。</summary>
    public int SampleRate { get; set; } = 16000;

    /// <summary>上行音频格式：pcm / opus。</summary>
    public string InputAudioFormat { get; set; } = "pcm";

    /// <summary>下行音频格式（可选，如 pcm），null 用服务端默认。</summary>
    public string? OutputAudioFormat { get; set; }

    /// <summary>
    /// 识别（ASR）模型，如 qwen3-asr-flash-realtime，写入 session.input_audio_transcription.model。
    /// 置 null 且 SourceLanguage 也为 null 时不下发该对象，即关闭源语音转写。
    /// </summary>
    public string? TranscriptionModel { get; set; } = "qwen3-asr-flash-realtime";

    /// <summary>源语种（如 zh），写入 session.input_audio_transcription.language；null 按 auto。</summary>
    public string? SourceLanguage { get; set; }

    /// <summary>目标语种（如 en），写入 session.translation.language。</summary>
    public string TargetLanguage { get; set; } = "en";

    /// <summary>源语种==目标语种时跳过文本输出。</summary>
    public bool? SkipSameLanguageText { get; set; }

    /// <summary>源语种==目标语种时跳过音频输出。</summary>
    public bool? SkipSameLanguageAudio { get; set; }

    /// <summary>翻译热词映射（源词 → 译词），写入 translation.corpus.phrases。</summary>
    public IDictionary<string, string>? CorpusPhrases { get; set; }

    /// <summary>服务端 VAD 灵敏度 [-1.0,1.0]。</summary>
    public double? VadThreshold { get; set; } = 0.5;

    /// <summary>句末静音判定时长 ms（翻译场景默认 1000）。</summary>
    public int VadSilenceMs { get; set; } = 1000;

    /// <summary>调试信息开关（DashScope 扩展字段）。</summary>
    public bool? EnableDebugInfo { get; set; }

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
/// Qwen 实时翻译（OpenAI Realtime 风格 WebSocket 协议，恒为服务端 VAD 流水线）。
/// 上行 16k（或 8k）单声道 16bit PCM（base64 内嵌），下行译文文本增量与译文语音。
///
/// <code>
/// using var tr = new QwenLiveTranslator(new QwenLiveTranslateOptions {
///     ApiKey = "sk-...", TargetLanguage = "en", SourceLanguage = "zh",
/// });
/// tr.TranslationTextDelta += (_, e) => Console.Write(e.Delta);
/// await tr.ConnectAsync();
/// await tr.AppendAudioAsync(pcmFrame);
/// await tr.FinishAsync();
/// </code>
/// </summary>
public sealed class QwenLiveTranslator : IAsyncDisposable
{
    private readonly QwenLiveTranslateOptions _options;
    private readonly QwenRealtimeChannel _channel;
    private int _state; // 0=Created 1=Connected 2=Finished/Disposed

    /// <summary>会话就绪（session.created + 已下发 session.update）。</summary>
    public event EventHandler<string?>? SessionReady;

    /// <summary>源语音识别中间结果（可为 null 关闭：不下发 input_audio_transcription 时无此事件）。</summary>
    public event EventHandler<QwenTranscriptEventArgs>? SourceTranscriptUpdated;

    /// <summary>源语音一句识别完成。</summary>
    public event EventHandler<QwenTranscriptEventArgs>? SourceTranscriptCompleted;

    /// <summary>译文增量。</summary>
    public event EventHandler<QwenTextDeltaEventArgs>? TranslationTextDelta;

    /// <summary>译文整句完成（全文）。</summary>
    public event EventHandler<QwenTranscriptEventArgs>? TranslationCompleted;

    /// <summary>译文语音分片（PCM，采样率以 session 配置/服务端为准）。</summary>
    public event EventHandler<QwenAudioChunkEventArgs>? TranslatedAudioChunk;

    /// <summary>本轮译文语音下发完毕。</summary>
    public event EventHandler? TranslatedAudioCompleted;

    /// <summary>一轮应答结束（response.done，含用量；翻译模式 usage 为会话累计值）。</summary>
    public event EventHandler<QwenResponseSummary>? ResponseCompleted;

    /// <summary>无法归类的服务端事件。</summary>
    public event EventHandler<QwenServerEventArgs>? RawServerEvent;

    /// <summary>服务端 error 事件或意外断连。</summary>
    public event EventHandler<DashScopeErrorEventArgs>? ErrorOccurred;

    public QwenLiveTranslator(QwenLiveTranslateOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options;
        DashScopeAuth.EnsureDashScopeUrl(options.Url);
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
    /// 建议 20ms/帧实时节奏；文件尾请自行补约 1s 静音帧帮助服务端 VAD 判尾。</summary>
    public Task AppendAudioAsync(ReadOnlyMemory<byte> pcm, CancellationToken ct = default)
    {
        var frame = QwenEventFrames.Build("input_audio_buffer.append", w =>
            w.WriteString("audio", Convert.ToBase64String(pcm.Span)));
        return _channel.SendRawEventAsync(frame, ct);
    }

    /// <summary>上行一帧图像（视频翻译，base64 编码，input_image_buffer.append）。</summary>
    public Task AppendImageAsync(string imageBase64, CancellationToken ct = default)
    {
        var frame = QwenEventFrames.Build("input_image_buffer.append", w =>
            w.WriteString("image", imageBase64));
        return _channel.SendRawEventAsync(frame, ct);
    }

    /// <summary>透传任意事件帧（逃生通道）。</summary>
    public Task SendRawEventAsync(string frameJson, CancellationToken ct = default)
        => _channel.SendRawEventAsync(frameJson, ct);

    /// <summary>
    /// 优雅收尾：按 <see cref="QwenLiveTranslateOptions.FinishMode"/>（默认按模型名判定）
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
            case "conversation.item.input_audio_transcription.delta":
            case "conversation.item.input_audio_transcription.text":
            {
                var text = root.Prop("text").AsString();
                var stash = root.Prop("stash").AsString();
                SourceTranscriptUpdated?.Invoke(this, new QwenTranscriptEventArgs(
                    string.IsNullOrEmpty(text) ? stash ?? string.Empty : text,
                    root.Prop("item_id").AsString()));
                return;
            }

            case "conversation.item.input_audio_transcription.completed":
                SourceTranscriptCompleted?.Invoke(this, new QwenTranscriptEventArgs(
                    root.Prop("transcript").AsString() ?? string.Empty,
                    root.Prop("item_id").AsString()));
                return;

            // 译文文本
            case "response.audio_transcript.delta":
            case "response.text.delta":
                TranslationTextDelta?.Invoke(this, new QwenTextDeltaEventArgs(
                    root.Prop("delta").AsString() ?? string.Empty,
                    root.Prop("item_id").AsString()));
                return;

            case "response.audio_transcript.text":
            case "response.text.text":
                TranslationTextDelta?.Invoke(this, new QwenTextDeltaEventArgs(
                    root.Prop("text").AsString() ?? string.Empty,
                    root.Prop("item_id").AsString()));
                return;

            case "response.audio_transcript.done":
            case "response.text.done":
                TranslationCompleted?.Invoke(this, new QwenTranscriptEventArgs(
                    root.Prop("transcript").AsString()
                        ?? root.Prop("text").AsString()
                        ?? string.Empty,
                    root.Prop("item_id").AsString()));
                return;

            case "response.audio.delta":
            {
                var b64 = root.Prop("delta").AsString();
                if (!string.IsNullOrEmpty(b64))
                {
                    TranslatedAudioChunk?.Invoke(this,
                        new QwenAudioChunkEventArgs(Convert.FromBase64String(b64)));
                }
                return;
            }

            case "response.audio.done":
                TranslatedAudioCompleted?.Invoke(this, EventArgs.Empty);
                return;

            case "response.done":
            {
                var response = root.Prop("response");
                var usage = response.Prop("usage");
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

    internal static string? BuildSessionUpdate(QwenLiveTranslateOptions o)
    {
        return QwenEventFrames.Build("session.update", w =>
        {
            w.WriteStartObject("session");
            JsonBuilder.StrArray(w, "modalities", o.Modalities);
            JsonBuilder.Bool(w, "enable_voice_clone", o.EnableVoiceClone);
            if (o.EnableVoiceClone == true)
            {
                w.WriteStartObject("voice_clone_options");
                w.WriteString("frequency", o.VoiceCloneFrequency);
                w.WriteEndObject();
            }
            JsonBuilder.Str(w, "voice", o.Voice);
            w.WriteNumber("sample_rate", o.SampleRate);
            if (o.TranscriptionModel is not null || o.SourceLanguage is not null)
            {
                w.WriteStartObject("input_audio_transcription");
                JsonBuilder.Str(w, "model", o.TranscriptionModel);
                JsonBuilder.Str(w, "language", o.SourceLanguage);
                w.WriteEndObject();
            }
            JsonBuilder.Str(w, "input_audio_format", o.InputAudioFormat);
            JsonBuilder.Str(w, "output_audio_format", o.OutputAudioFormat);

            // 翻译场景恒为 server_vad（无 push-to-talk 分支）
            w.WriteStartObject("turn_detection");
            w.WriteString("type", "server_vad");
            JsonBuilder.Real(w, "threshold", o.VadThreshold);
            JsonBuilder.Num(w, "silence_duration_ms", o.VadSilenceMs);
            w.WriteEndObject();

            w.WriteStartObject("translation");
            w.WriteString("language", o.TargetLanguage);
            if (o.SkipSameLanguageText is not null || o.SkipSameLanguageAudio is not null)
            {
                w.WriteStartObject("same_language_skip_options");
                JsonBuilder.Bool(w, "skip_text", o.SkipSameLanguageText);
                JsonBuilder.Bool(w, "skip_audio", o.SkipSameLanguageAudio);
                w.WriteEndObject();
            }
            if (o.CorpusPhrases is { Count: > 0 })
            {
                w.WriteStartObject("corpus");
                w.WriteStartObject("phrases");
                foreach (var kv in o.CorpusPhrases) w.WriteString(kv.Key, kv.Value);
                w.WriteEndObject();
                w.WriteEndObject();
            }
            w.WriteEndObject();

            JsonBuilder.Bool(w, "enable_debug_info", o.EnableDebugInfo);
            w.WriteEndObject();
        });
    }

    public async ValueTask DisposeAsync()
    {
        Interlocked.Exchange(ref _state, 2);
        await _channel.DisposeAsync().ConfigureAwait(false);
    }
}
