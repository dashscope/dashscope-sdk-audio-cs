// Copyright (c) Alibaba, Inc. and its affiliates.
using System.Text.Json.Nodes;
using DashScope.Internal;

namespace DashScope.Speech;

/// <summary>识别句子事件参数。</summary>
public sealed class RecognitionSentenceEventArgs : EventArgs
{
    public RecognitionSentenceEventArgs(RecognitionSentence sentence, JsonObject? rawPayload)
    {
        Sentence = sentence;
        RawPayload = rawPayload;
    }

    /// <summary>解析后的句子结构。</summary>
    public RecognitionSentence Sentence { get; }

    /// <summary>result-generated 帧的 payload 原文（排查用）。</summary>
    public JsonObject? RawPayload { get; }
}

/// <summary>识别完成事件参数。</summary>
public sealed class TranscriptionCompletedEventArgs : EventArgs
{
    /// <summary>服务端 usage.duration（秒），部分模型在 task-finished 中携带。</summary>
    public float? UsageDurationSeconds { get; init; }

    /// <summary>task-finished 帧的 payload 原文。</summary>
    public JsonObject? RawPayload { get; init; }
}

/// <summary>词级时间戳。</summary>
public sealed class RecognitionWord
{
    /// <summary>词起始时间（相对音频起点，毫秒）。</summary>
    public long BeginTimeMs { get; init; }

    /// <summary>词结束时间（毫秒），中间结果可能为 null。</summary>
    public long? EndTimeMs { get; init; }

    /// <summary>词文本（英文词可能带尾随空格）。</summary>
    public string Text { get; init; } = string.Empty;

    /// <summary>该词后的标点，无标点为空串。</summary>
    public string Punctuation { get; init; } = string.Empty;

    /// <summary>false 表示该词时间戳后续仍可能被修正（仅中间结果）。</summary>
    public bool? Fixed { get; init; }

    /// <summary>说话人编号，未开说话人分离为 null。</summary>
    public string? SpeakerId { get; init; }
}

/// <summary>一句识别结果（中间或最终）。</summary>
public sealed class RecognitionSentence
{
    /// <summary>句子序号，从 1 递增。</summary>
    public int SentenceId { get; init; }

    /// <summary>句子起始时间（相对音频起点，毫秒）。</summary>
    public long BeginTimeMs { get; init; }

    /// <summary>句子结束时间（毫秒）；未结束为 null。</summary>
    public long? EndTimeMs { get; init; }

    /// <summary>句子文本。</summary>
    public string Text { get; init; } = string.Empty;

    /// <summary>是否句首报文（sentence_begin=true）。</summary>
    public bool IsBegin { get; init; }

    /// <summary>是否句尾报文（sentence_end=true，文本已固化）。</summary>
    public bool IsEnd { get; init; }

    /// <summary>声道号。</summary>
    public int ChannelId { get; init; }

    /// <summary>说话人编号，未开分离为 null。</summary>
    public string? SpeakerId { get; init; }

    /// <summary>词级时间戳。</summary>
    public IReadOnlyList<RecognitionWord> Words { get; init; } = Array.Empty<RecognitionWord>();

    /// <summary>下一句预备文本（stash，句尾报文携带的下一句预览），无则为 null。</summary>
    public string? StashText { get; init; }

    /// <summary>request_id。</summary>
    public string? RequestId { get; init; }

    internal static RecognitionSentence? Parse(JsonNode? outputNode)
    {
        // 注意：实际报文 payload.output 内还嵌套一个内容重复的 output 字段，为服务端冗余结构，
        // 解析时直接取 payload.output.sentence。
        var s = outputNode.Prop("sentence");
        var text = s.Prop("text").AsString() ?? outputNode.Prop("text").AsString() ?? string.Empty;
        if (s is null && outputNode.Prop("text") is null) return null;

        var words = new List<RecognitionWord>();
        if (s.Prop("words") is JsonArray wordArray)
        {
            foreach (var w in wordArray)
            {
                words.Add(new RecognitionWord
                {
                    BeginTimeMs = w.Prop("begin_time").AsLong() ?? 0,
                    EndTimeMs = w.Prop("end_time").AsLong(),
                    Text = w.Prop("text").AsString() ?? string.Empty,
                    Punctuation = w.Prop("punctuation").AsString() ?? string.Empty,
                    Fixed = w.Prop("fixed").AsBool(),
                    SpeakerId = w.Prop("speaker_id").AsString(),
                });
            }
        }

        var stash = s.Prop("stash");
        return new RecognitionSentence
        {
            SentenceId = s.Prop("sentence_id").AsInt() ?? 0,
            BeginTimeMs = s.Prop("begin_time").AsLong() ?? 0,
            EndTimeMs = s.Prop("end_time").AsLong(),
            Text = text,
            IsBegin = s.Prop("sentence_begin").AsBool() ?? false,
            IsEnd = s.Prop("sentence_end").AsBool() ?? false,
            ChannelId = s.Prop("channel_id").AsInt() ?? 0,
            SpeakerId = s.Prop("speaker_id").AsString(),
            Words = words,
            StashText = stash.Prop("text").AsString(),
            RequestId = outputNode.Prop("request_id").AsString(),
        };
    }
}

/// <summary><see cref="FunAsrSpeechTranscriber"/> 配置。</summary>
public sealed class FunAsrTranscriberOptions
{
    /// <summary>百炼 API Key（sk-xxx）。未设置时读取环境变量 DASHSCOPE_API_KEY。</summary>
    public string? ApiKey { get; set; }

    /// <summary>服务地址，固定为百炼推理通道。</summary>
    public string Url { get; set; } = "wss://dashscope.aliyuncs.com/api-ws/v1/inference";

    /// <summary>业务空间 ID（X-DashScope-WorkSpace 头），可选。</summary>
    public string? WorkspaceId { get; set; }

    /// <summary>
    /// 模型名。默认 <c>qwen-audio-3.1-asr-flash-streaming</c>（持续下发中间结果）；
    /// 同族的 <c>qwen-audio-3.1-asr-flash-message</c> 只出定稿、<c>fun-asr-realtime</c> 与
    /// <c>paraformer-realtime-v2</c> 也走同一协议与同一参数面，可显式指定。
    /// </summary>
    public string Model { get; set; } = "qwen-audio-3.1-asr-flash-streaming";

    /// <summary>上行音频格式：pcm / opus / wav / mp3 / speex / aac，默认 pcm。</summary>
    public string Format { get; set; } = "pcm";

    /// <summary>上行音频采样率，PCM 单声道 16bit，默认 16000。</summary>
    public int SampleRate { get; set; } = 16000;

    /// <summary>true=语义断句（更准、延迟高）；false=VAD 断句（低延迟）。null 不下发。</summary>
    public bool? SemanticPunctuationEnabled { get; set; }

    /// <summary>VAD 断句静音阈值（毫秒，建议 200~6000，常用 800~1300），仅 VAD 断句生效。</summary>
    public int? MaxSentenceSilence { get; set; }

    /// <summary>多阈值断句模式，降低语音后段断句延迟。</summary>
    public bool? MultiThresholdModeEnabled { get; set; }

    /// <summary>
    /// 是否返回中间结果。null 不下发，由服务端决定。
    /// 真机实测各模型表现不一：<c>qwen-audio-3.1-asr-flash-message</c> 默认<strong>一条中间结果都不发</strong>，
    /// 必须显式置 true 才有；<c>qwen-audio-*-asr-flash-streaming</c> 与 <c>fun-asr-realtime</c>
    /// 无论 true/false 都会发。所以「拿不到中间结果」时先按模型名判断该不该设它。
    /// </summary>
    public bool? IntermediateResultEnabled { get; set; }

    /// <summary>语气词过滤。</summary>
    public bool? DisfluencyRemovalEnabled { get; set; }

    /// <summary>方言保留。</summary>
    public bool? KeepDialect { get; set; }

    /// <summary>心跳保持长连接。</summary>
    public bool? Heartbeat { get; set; }

    /// <summary>预编译热词表 ID。</summary>
    public string? VocabularyId { get; set; }

    /// <summary>即时热词（词 → 权重 1~5，或 50 表示超级热词）。</summary>
    public IDictionary<string, int>? Vocabulary { get; set; }

    /// <summary>语种提示，如 ["zh"]；Fun-ASR 系列仅第一个生效。</summary>
    public IList<string>? LanguageHints { get; set; }

    /// <summary>噪音判定阈值（-1~1）。仅大于 -2 的值才会下发。</summary>
    public float? SpeechNoiseThreshold { get; set; }

    /// <summary>敏感词过滤配置，字符串形态的内嵌 JSON，原样下发。</summary>
    public string? SpecialWordFilter { get; set; }

    /// <summary>逃生通道：JSON 对象文本，属性平铺合并进 payload.parameters。</summary>
    public string? ExtraParametersJson { get; set; }

    /// <summary>WebSocket 建连超时。</summary>
    public TimeSpan ConnectTimeout { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>等待 task-started 超时。</summary>
    public TimeSpan StartTimeout { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>等待 task-finished 超时（StopAsync 用）。</summary>
    public TimeSpan StopTimeout { get; set; } = TimeSpan.FromSeconds(30);
}

/// <summary>
/// 百炼 Fun-ASR 实时语音识别（WebSocket 双工流式）。
///
/// <code>
/// using var asr = new FunAsrSpeechTranscriber(new FunAsrTranscriberOptions { ApiKey = "sk-..." });
/// asr.SentenceEnd += (_, e) => Console.WriteLine(e.Sentence.Text);
/// await asr.StartAsync();
/// await asr.SendAudioAsync(pcmFrame);   // 16k 单声道 16bit PCM，建议 20ms/640B 节奏
/// await asr.StopAsync();                // finish-task 并等待最后一句与 task-finished
/// </code>
/// </summary>
public sealed class FunAsrSpeechTranscriber : IAsyncDisposable
{
    private readonly FunAsrTranscriberOptions _options;
    private readonly TaskProtocolConnection _connection;
    private int _state; // 0=Created 1=Started 2=Stopping/Stopped
    // 终态事件只发一次：StopAsync 允许重复调用（第二次直接复用 task-finished 结果），
    // 但业务常用 Completed 做计数、埋点或结算，重放等于凭空多一次。
    private int _completedRaised;

    /// <summary>已收到 task-started，此后可以送音频。</summary>
    public event EventHandler? TranscriberStarted;

    /// <summary>一句开始（sentence_begin=true）。</summary>
    public event EventHandler<RecognitionSentenceEventArgs>? SentenceBegin;

    /// <summary>句子中间结果（动态修正）。</summary>
    public event EventHandler<RecognitionSentenceEventArgs>? PartialResult;

    /// <summary>一句话识别完成（sentence_end=true，文本已固化）。</summary>
    public event EventHandler<RecognitionSentenceEventArgs>? SentenceEnd;

    /// <summary>任务完成（task-finished）。StopAsync 返回前必然已触发。</summary>
    public event EventHandler<TranscriptionCompletedEventArgs>? Completed;

    /// <summary>任务失败（task-failed 或意外断连）。payload 型错误以 ServerErrorCode/ServerErrorMessage 为准。</summary>
    public event EventHandler<DashScopeErrorEventArgs>? Failed;

    public FunAsrSpeechTranscriber(FunAsrTranscriberOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options;
        DashScopeAuth.EnsureDashScopeUrl(options.Url);
        _connection = new TaskProtocolConnection(
            new Uri(options.Url),
            DashScopeAuth.ResolveApiKey(options.ApiKey),
            options.WorkspaceId,
            options.ConnectTimeout)
        {
            OnResultGenerated = HandleResultGenerated,
            OnFault = args => Failed?.Invoke(this, args),
        };
    }

    /// <summary>本次识别任务 ID（排查用）。</summary>
    public string TaskId => _connection.TaskId;

    /// <summary>建立连接、发送 run-task 并等待 task-started。</summary>
    public async Task StartAsync(CancellationToken ct = default)
    {
        if (Interlocked.CompareExchange(ref _state, 1, 0) != 0)
        {
            throw new DashScopeException(DashScopeErrorCode.StateInvalid,
                $"当前状态不允许 StartAsync（TaskId={TaskId}）。");
        }

        var payload = BuildRunTaskPayload(_options);
        try
        {
            await _connection.StartAsync(payload, _options.StartTimeout, ct).ConfigureAwait(false);
        }
        catch
        {
            Interlocked.Exchange(ref _state, 0);
            throw;
        }
        TranscriberStarted?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// 上送一帧二进制音频。须 StartAsync 成功后调用；
    /// 建议按实时速率推送（16k 单声道 16bit：每 20ms 送 640 字节），过快会被服务端限流。
    /// finish-task 之后不允许再送音频。
    /// </summary>
    public Task SendAudioAsync(ReadOnlyMemory<byte> pcmFrame, CancellationToken ct = default)
    {
        if (_state != 1)
        {
            throw new DashScopeException(DashScopeErrorCode.StateInvalid,
                "识别任务未就绪（需 StartAsync 成功后、StopAsync 之前送音频）。");
        }
        return _connection.SendBinaryAsync(pcmFrame, ct);
    }

    /// <summary>运行中通过 continue-task 追加上下文（payload.input.context）。</summary>
    public Task SendContextAsync(JsonArray context, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        var frame = JsonBuilder.Build(w =>
        {
            w.WriteStartObject();
            w.WriteStartObject("header");
            w.WriteString("action", "continue-task");
            w.WriteString("task_id", TaskId);
            w.WriteString("streaming", "duplex");
            w.WriteEndObject();
            w.WriteStartObject("payload");
            w.WriteStartObject("input");
            w.WritePropertyName("context");
            w.WriteRawValue(context.ToJsonString());
            w.WriteEndObject();
            w.WriteEndObject();
            w.WriteEndObject();
        });
        return _connection.SendTextAsync(frame, ct);
    }

    /// <summary>
    /// 正常收尾：发送 finish-task，继续接收剩余句尾结果，直到 task-finished
    /// （触发 <see cref="Completed"/> 后返回）。
    /// 重复调用是安全的：第二次不再发协议帧，直接复用同一次 task-finished 的结果返回，
    /// 且 <see cref="Completed"/> 不会再触发一次。
    /// </summary>
    public async Task StopAsync(CancellationToken ct = default)
    {
        if (_state != 1 && _state != 2)
        {
            throw new DashScopeException(DashScopeErrorCode.StateInvalid,
                $"当前状态不允许 StopAsync（TaskId={TaskId}）。");
        }
        Interlocked.Exchange(ref _state, 2);

        var payload = await _connection
            .FinishAsync(inputDirective: null, _options.StopTimeout, ct)
            .ConfigureAwait(false);

        float? duration = null;
        var usage = payload.Prop("usage");
        if (usage is not null)
        {
            duration = (float)(usage.Prop("duration").AsDouble() ?? 0);
        }
        if (Interlocked.CompareExchange(ref _completedRaised, 1, 0) == 0)
        {
            Completed?.Invoke(this, new TranscriptionCompletedEventArgs
            {
                UsageDurationSeconds = duration,
                RawPayload = payload,
            });
        }
    }

    /// <summary>
    /// 立即终止：不发 finish-task、直接断开，在途结果丢弃，不触发 <see cref="Completed"/>。
    /// 幂等（重复调用、收尾之后再调用都不抛）；本端主动取消也不触发 <see cref="Failed"/>。
    /// 若此时有另一处 <see cref="StopAsync"/> 正在等 task-finished，它会以
    /// 240069「任务已取消。」结束——也就是说 <c>StopAsync</c> 与 <c>CancelAsync</c>
    /// 不该并发调用，真并发时请准备好接住这一个异常。
    /// </summary>
    public Task CancelAsync() => _connection.CancelAsync();

    /// <summary>
    /// 便捷方法：把整段 PCM 流按帧实时送完并正常收尾，返回所有固化句子。
    /// frameMilliseconds 为分片节奏（默认 20ms/帧）。
    /// </summary>
    public async Task<IReadOnlyList<RecognitionSentence>> TranscribePcmStreamAsync(
        Stream pcm, int frameMilliseconds = 20, CancellationToken ct = default)
    {
        var sentences = new List<RecognitionSentence>();
        void OnEnd(object? _, RecognitionSentenceEventArgs e) { lock (sentences) sentences.Add(e.Sentence); }
        SentenceEnd += OnEnd;
        try
        {
            await StartAsync(ct).ConfigureAwait(false);
            int frameBytes = Math.Max(2, _options.SampleRate / 1000 * frameMilliseconds * 2);
            var buffer = new byte[frameBytes];
            int read;
            while ((read = await pcm.ReadAtLeastAsync(buffer, frameBytes, throwOnEndOfStream: false, ct)
                        .ConfigureAwait(false)) > 0)
            {
                await SendAudioAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                await Task.Delay(frameMilliseconds, ct).ConfigureAwait(false);
            }
            await StopAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            SentenceEnd -= OnEnd;
        }
        return sentences;
    }

    private void HandleResultGenerated(JsonObject? payload)
    {
        var output = payload.Prop("output");
        var sentence = RecognitionSentence.Parse(output);
        if (sentence is null) return;

        var args = new RecognitionSentenceEventArgs(sentence, payload);
        // 事件判定：sentence_end → 句尾；sentence_begin → 句首；否则中间结果
        if (sentence.IsEnd) SentenceEnd?.Invoke(this, args);
        else if (sentence.IsBegin) SentenceBegin?.Invoke(this, args);
        else PartialResult?.Invoke(this, args);
    }

    internal static JsonObject BuildRunTaskPayload(FunAsrTranscriberOptions o)
    {
        var json = JsonBuilder.Build(w =>
        {
            w.WriteStartObject();
            w.WriteString("task_group", "audio");
            w.WriteString("task", "asr");
            w.WriteString("function", "recognition");
            w.WriteString("model", o.Model);
            w.WriteStartObject("input");
            w.WriteEndObject();
            w.WriteStartObject("parameters");
            w.WriteString("format", o.Format);
            w.WriteNumber("sample_rate", o.SampleRate);
            JsonBuilder.Bool(w, "semantic_punctuation_enabled", o.SemanticPunctuationEnabled);
            JsonBuilder.Num(w, "max_sentence_silence", o.MaxSentenceSilence);
            JsonBuilder.Bool(w, "multi_threshold_mode_enabled", o.MultiThresholdModeEnabled);
            JsonBuilder.Bool(w, "intermediate_result_enabled", o.IntermediateResultEnabled);
            JsonBuilder.Bool(w, "disfluency_removal_enabled", o.DisfluencyRemovalEnabled);
            JsonBuilder.Bool(w, "keep_dialect", o.KeepDialect);
            JsonBuilder.Bool(w, "heartbeat", o.Heartbeat);
            JsonBuilder.Str(w, "vocabulary_id", o.VocabularyId);
            JsonBuilder.WeightMap(w, "vocabulary", o.Vocabulary);
            JsonBuilder.StrArray(w, "language_hints", o.LanguageHints);
            if (o.SpeechNoiseThreshold is { } noise && noise > -2)
            {
                w.WriteNumber("speech_noise_threshold", noise);
            }
            JsonBuilder.Str(w, "special_word_filter", o.SpecialWordFilter);
            JsonBuilder.MergeRawObject(w, o.ExtraParametersJson);
            w.WriteEndObject();
            w.WriteEndObject();
        });
        return JsonNode.Parse(json)!.AsObject();
    }

    public async ValueTask DisposeAsync() => await _connection.DisposeAsync().ConfigureAwait(false);
}
