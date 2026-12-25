// Copyright (c) Alibaba, Inc. and its affiliates.
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using DashScope.Internal;

namespace DashScope.Transcription;

/// <summary>Flash 请求中的上下文消息（可选，帮助模型理解领域术语）。</summary>
public sealed class FlashContextMessage
{
    /// <summary>角色：user（上一轮识别结果，type=input_text）或 assistant（上一轮回复，type=text）。</summary>
    public required FlashContextRole Role { get; init; }

    /// <summary>上下文文本。每轮 user+assistant 合计 ≤400 字符。</summary>
    public required string Text { get; init; }
}

/// <summary>Flash 上下文消息角色。</summary>
public enum FlashContextRole
{
    /// <summary>用户侧（type=input_text）。</summary>
    User,
    /// <summary>助手侧（type=text）。</summary>
    Assistant,
}

/// <summary>Fun-ASR Flash 单次同步转写请求。</summary>
public sealed class FlashTranscriptionRequest
{
    /// <summary>模型名：qwen-audio-3.1-asr-flash、fun-asr-flash 等（可带日期后缀）。</summary>
    public string Model { get; set; } = "qwen-audio-3.1-asr-flash";

    /// <summary>
    /// 待转写音频，三种形态自动识别：
    /// ① http(s):// 公网 URL；② data:audio/...;base64,... Data URI；③ 本地文件路径（自动读盘转 Base64）。
    /// </summary>
    public required string Audio { get; set; }

    /// <summary>音频格式（wav/mp3/opus/aac/pcm）。本地文件转 Base64 时也用于 MIME。</summary>
    public string Format { get; set; } = "wav";

    /// <summary>采样率（协议上为字符串下发，如 "16000"）。null 不下发。</summary>
    public int? SampleRate { get; set; }

    /// <summary>预编译热词表 ID。</summary>
    public string? VocabularyId { get; set; }

    /// <summary>即时热词（词 → 权重）。</summary>
    public IDictionary<string, int>? Vocabulary { get; set; }

    /// <summary>语种提示。</summary>
    public IList<string>? LanguageHints { get; set; }

    /// <summary>方言保留（代码级支持，文档未列，原样透传）。</summary>
    public bool? KeepDialect { get; set; }

    /// <summary>说话人分离（代码级支持，文档未列，原样透传）。</summary>
    public bool? SpeakerDiarizationEnabled { get; set; }

    /// <summary>上下文消息（自动置于音频消息之前；含音频的 user 消息必须在最后）。</summary>
    public IList<FlashContextMessage>? Context { get; set; }

    /// <summary>逃生通道：JSON 对象文本，属性平铺合并进 parameters。</summary>
    public string? ExtraParametersJson { get; set; }
}

/// <summary>Flash 词级时间戳。</summary>
public sealed class FlashWord
{
    public long BeginTimeMs { get; init; }

    public long? EndTimeMs { get; init; }

    public string Text { get; init; } = string.Empty;

    public string Punctuation { get; init; } = string.Empty;

    /// <summary>false 表示该词时间戳后续可能调整（仅中间帧）。</summary>
    public bool? Fixed { get; init; }
}

/// <summary>Flash 句子结果（output.sentence）。</summary>
public sealed class FlashSentence
{
    public int SentenceId { get; init; }

    public bool SentenceEnd { get; init; }

    public long BeginTimeMs { get; init; }

    /// <summary>仅 sentence_end=true 时返回。</summary>
    public long? EndTimeMs { get; init; }

    public string Text { get; init; } = string.Empty;

    public int ChannelId { get; init; }

    public IReadOnlyList<FlashWord> Words { get; init; } = Array.Empty<FlashWord>();

    public static FlashSentence Parse(JsonNode? sentenceNode) => new()
    {
        SentenceId = sentenceNode.Prop("sentence_id").AsInt() ?? 0,
        SentenceEnd = sentenceNode.Prop("sentence_end").AsBool() ?? false,
        BeginTimeMs = sentenceNode.Prop("begin_time").AsLong() ?? 0,
        EndTimeMs = sentenceNode.Prop("end_time").AsLong(),
        Text = sentenceNode.Prop("text").AsString() ?? string.Empty,
        ChannelId = sentenceNode.Prop("channel_id").AsInt() ?? 0,
        Words = sentenceNode.Prop("words") is JsonArray wa
            ? wa.Select(word => new FlashWord
            {
                BeginTimeMs = word.Prop("begin_time").AsLong() ?? 0,
                EndTimeMs = word.Prop("end_time").AsLong(),
                Text = word.Prop("text").AsString() ?? string.Empty,
                Punctuation = word.Prop("punctuation").AsString() ?? string.Empty,
                Fixed = word.Prop("fixed").AsBool(),
            }).ToList()
            : Array.Empty<FlashWord>(),
    };
}

/// <summary>Flash 转写结果（单次响应即最终结果）。</summary>
public sealed class FlashTranscriptionResult
{
    /// <summary>request_id（Flash 协议没有异步 task_id，以此作逻辑任务 ID 排障）。</summary>
    public required string RequestId { get; init; }

    /// <summary>完整识别文本（output.text）。</summary>
    public string Text { get; init; } = string.Empty;

    public FlashSentence Sentence { get; init; } = new();

    /// <summary>已处理音频时长（秒），句终事件返回。</summary>
    public long? UsageDurationSeconds { get; init; }

    /// <summary>响应原文。</summary>
    public JsonObject? Raw { get; init; }
}

/// <summary><see cref="FunAsrFlashFileTranscriber"/> 配置。</summary>
public sealed class FlashFileTranscriberOptions
{
    /// <summary>百炼 API Key（sk-xxx）。未设置时读取环境变量 DASHSCOPE_API_KEY。</summary>
    public string? ApiKey { get; set; }

    /// <summary>
    /// 提交端点。公网默认 https://dashscope.aliyuncs.com/api/v1/services/aigc/multimodal-generation/generation；
    /// 业务空间专属域名形如 https://{WorkspaceId}.cn-beijing.maas.aliyuncs.com/...。
    /// </summary>
    public string Url { get; set; } =
        "https://dashscope.aliyuncs.com/api/v1/services/aigc/multimodal-generation/generation";

    /// <summary>业务空间 ID（X-DashScope-WorkSpace 头），可选。</summary>
    public string? WorkspaceId { get; set; }

    /// <summary>HTTP 超时（同步等待整段音频识别完成，默认 2 分钟）。</summary>
    public TimeSpan HttpTimeout { get; set; } = TimeSpan.FromMinutes(2);
}

/// <summary>
/// 百炼 Fun-ASR Flash 录音文件转写（单次同步 HTTPS）：
/// POST multimodal-generation 端点，音频以 URL / Data URI 形式放在 input.messages 里，
/// 一个响应直接返回结果；也支持 SSE 流式获取中间结果（<see cref="TranscribeStreamingAsync"/>）。
/// 适用于 fun-asr-flash、qwen-audio-*-asr-flash 等模型；
/// 需说话人分离/多声道/敏感词过滤请用 <see cref="FunAsrFileTranscriber"/>（异步两段式）。
/// </summary>
public sealed class FunAsrFlashFileTranscriber : IDisposable
{
    private readonly FlashFileTranscriberOptions _options;
    private readonly string _apiKey;
    private readonly Uri _submitUri;
    private readonly DashScopeHttp _http;

    public FunAsrFlashFileTranscriber(FlashFileTranscriberOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options;
        DashScopeAuth.EnsureDashScopeUrl(options.Url);
        _apiKey = DashScopeAuth.ResolveApiKey(options.ApiKey);
        _submitUri = new Uri(options.Url);
        _http = new DashScopeHttp(options.HttpTimeout);
    }

    /// <summary>单次同步转写（X-DashScope-SSE: disable），返回固化最终结果。</summary>
    public async Task<FlashTranscriptionResult> TranscribeAsync(
        FlashTranscriptionRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var httpRequest = await BuildRequestAsync(request, sse: false, ct).ConfigureAwait(false);
        var response = await _http.SendAsStringAsync(httpRequest, ct, "Flash 转写")
            .ConfigureAwait(false);
        var node = DashScopeHttp.ParseJson(response)
            ?? throw DashScopeHttp.InvalidResponse("Flash 转写", response);

        var output = node.Prop("output");
        var sentenceNode = output.Prop("sentence");
        // SDK 成功判定：output.sentence.sentence_end 必须存在且为 true
        if (output is null || sentenceNode is null || sentenceNode.Prop("sentence_end").AsBool() != true)
        {
            throw new DashScopeException(
                DashScopeErrorCode.HttpServerError,
                $"Flash 转写未返回句终结果（sentence_end!=true）。原文: {response[..Math.Min(256, response.Length)]}",
                requestId: node.Prop("request_id").AsString());
        }

        return new FlashTranscriptionResult
        {
            RequestId = node.Prop("request_id").AsString() ?? string.Empty,
            Text = output.Prop("text").AsString() ?? string.Empty,
            Sentence = FlashSentence.Parse(sentenceNode),
            UsageDurationSeconds = node.Prop("usage").Prop("duration").AsLong(),
            Raw = node as JsonObject,
        };
    }

    /// <summary>
    /// SSE 流式转写（X-DashScope-SSE: enable）：逐帧返回句子中间/最终结果，
    /// sentence_end=true 的帧为终态。音频时长 &lt;1 分钟时服务端可能只返回最终一帧。
    /// </summary>
    public async IAsyncEnumerable<FlashTranscriptionResult> TranscribeStreamingAsync(
        FlashTranscriptionRequest request,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var httpRequest = await BuildRequestAsync(request, sse: true, ct).ConfigureAwait(false);

        HttpResponseMessage response;
        try
        {
            response = await _http.Client
                .SendAsync(httpRequest, HttpCompletionOption.ResponseHeadersRead, ct)
                .ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            throw new DashScopeException(
                DashScopeErrorCode.HttpSendFailed, $"Flash 转写请求失败: {ex.Message}", innerException: ex);
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                var errorBody = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                throw DashScopeHttp.FromHttp((int)response.StatusCode, errorBody, "Flash 转写");
            }

            using var stream = await response.Content
                .ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var reader = new StreamReader(stream, System.Text.Encoding.UTF8);

            string? line;
            string? eventType = null;
            string? data = null;
            while ((line = await reader.ReadLineAsync(ct).ConfigureAwait(false)) is not null)
            {
                line = line.TrimEnd('\r');
                if (line.Length == 0)
                {
                    // 帧结束（id:/event:/:HTTP_STATUS/data:）
                    if (data is not null)
                    {
                        if (eventType == "error")
                        {
                            throw DashScopeHttp.FromHttp(200, data, "Flash 转写 SSE");
                        }
                        var node = DashScopeHttp.ParseJson(data);
                        var output = node.Prop("output");
                        var sentenceNode = output.Prop("sentence");
                        if (sentenceNode is not null)
                        {
                            yield return new FlashTranscriptionResult
                            {
                                RequestId = node.Prop("request_id").AsString() ?? string.Empty,
                                Text = output.Prop("text").AsString() ?? string.Empty,
                                Sentence = FlashSentence.Parse(sentenceNode),
                                UsageDurationSeconds = node.Prop("usage").Prop("duration").AsLong(),
                                Raw = node as JsonObject,
                            };
                        }
                    }
                    eventType = null;
                    data = null;
                    continue;
                }
                if (line.StartsWith("event:", StringComparison.Ordinal))
                {
                    eventType = line[6..].Trim();
                }
                else if (line.StartsWith("data:", StringComparison.Ordinal))
                {
                    data = line[5..].Trim();
                }
                // id: 与 :HTTP_STATUS 注释行忽略
            }
        }
    }

    private async Task<HttpRequestMessage> BuildRequestAsync(
        FlashTranscriptionRequest r, bool sse, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(r.Model))
        {
            throw new DashScopeException(DashScopeErrorCode.IllegalParam, "缺少 model。");
        }
        if (string.IsNullOrEmpty(r.Audio))
        {
            throw new DashScopeException(DashScopeErrorCode.IllegalParam, "缺少 Audio。");
        }
        if (!FunAsrModelRouting.IsFlashFileTransModel(r.Model))
        {
            // qwen-audio-*-asr-flash-streaming / -message 的名字长得像 Flash，但真机实测它们只在
            // 实时识别 task 协议上存在（这一面报 ModelNotFound）。光说「命名不符合 Flash 规则」
            // 会把人引去改模型名，其实该换的是客户端类。
            string hint = ModelRouting.IsRealtimeTranscriptionModel(r.Model)
                ? "该名字只在实时语音识别（task 双工协议）上存在，请改用 FunAsrSpeechTranscriber。"
                : "将走异步报文并必然失败；异步两段式请改用 FunAsrFileTranscriber。";
            throw new DashScopeException(
                DashScopeErrorCode.IllegalParam,
                $"模型 {r.Model} 命名不符合 Flash 规则（qwen-audio-<版本>-asr-flash[-日期] 或 fun-asr-flash[-日期]）；{hint}");
        }

        var audioData = await ResolveAudioDataAsync(r, ct).ConfigureAwait(false);
        var body = BuildBody(r, audioData);

        var request = _http.NewRequest(HttpMethod.Post, _submitUri, _apiKey, _options.WorkspaceId);
        request.Headers.TryAddWithoutValidation("X-DashScope-SSE", sse ? "enable" : "disable");
        request.Content = DashScopeHttp.JsonContent(body);
        return request;
    }

    /// <summary>URL/Data URI 原样透传；本地文件读盘转 data:audio/&lt;format&gt;;base64,...</summary>
    internal static async Task<string> ResolveAudioDataAsync(FlashTranscriptionRequest r, CancellationToken ct)
    {
        var audio = r.Audio.Trim();
        if (audio.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || audio.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            || audio.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            return audio;
        }

        if (!File.Exists(audio))
        {
            // 与 C++ SDK 行为一致：不是 URL 也不是可读文件时原样下发，由服务端报错
            return audio;
        }

        var bytes = await File.ReadAllBytesAsync(audio, ct).ConfigureAwait(false);
        var mime = "audio/" + (string.IsNullOrWhiteSpace(r.Format) ? "wav" : r.Format.Trim());
        return $"data:{mime};base64,{Convert.ToBase64String(bytes)}";
    }

    internal static string BuildBody(FlashTranscriptionRequest r, string audioData)
    {
        return JsonBuilder.Build(w =>
        {
            w.WriteStartObject();
            w.WriteString("model", r.Model);
            w.WriteStartObject("input");
            w.WriteStartArray("messages");

            // 上下文消息在前，含 input_audio 的 user 消息必须最后
            if (r.Context is { Count: > 0 })
            {
                foreach (var c in r.Context)
                {
                    w.WriteStartObject();
                    w.WriteString("role", c.Role == FlashContextRole.User ? "user" : "assistant");
                    w.WriteStartArray("content");
                    w.WriteStartObject();
                    w.WriteString("type", c.Role == FlashContextRole.User ? "input_text" : "text");
                    w.WriteString("text", c.Text);
                    w.WriteEndObject();
                    w.WriteEndArray();
                    w.WriteEndObject();
                }
            }

            w.WriteStartObject();
            w.WriteString("role", "user");
            w.WriteStartArray("content");
            w.WriteStartObject();
            w.WriteString("type", "input_audio");
            w.WriteStartObject("input_audio");
            w.WriteString("data", audioData);
            w.WriteEndObject();
            w.WriteEndObject();
            w.WriteEndArray();
            w.WriteEndObject();

            w.WriteEndArray();
            w.WriteEndObject();

            // parameters 恒输出（workspace 专属域名要求）
            w.WriteStartObject("parameters");
            JsonBuilder.Str(w, "format", r.Format);
            if (r.SampleRate is { } sr && sr > 0) w.WriteString("sample_rate", sr.ToString());
            JsonBuilder.Str(w, "vocabulary_id", r.VocabularyId);
            JsonBuilder.WeightMap(w, "vocabulary", r.Vocabulary);
            JsonBuilder.StrArray(w, "language_hints", r.LanguageHints);
            JsonBuilder.Bool(w, "keep_dialect", r.KeepDialect);
            JsonBuilder.Bool(w, "speaker_diarization_enabled", r.SpeakerDiarizationEnabled);
            JsonBuilder.MergeRawObject(w, r.ExtraParametersJson);
            w.WriteEndObject();
            w.WriteEndObject();
        });
    }

    public void Dispose() => _http.Dispose();
}
