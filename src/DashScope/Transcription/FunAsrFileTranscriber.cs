// Copyright (c) Alibaba, Inc. and its affiliates.
using System.Text.Json.Nodes;
using DashScope.Internal;

namespace DashScope.Transcription;

/// <summary><see cref="FunAsrFileTranscriber"/> 配置。</summary>
public sealed class FileTranscriberOptions
{
    /// <summary>百炼 API Key（sk-xxx）。未设置时读取环境变量 DASHSCOPE_API_KEY。</summary>
    public string? ApiKey { get; set; }

    /// <summary>
    /// 提交端点。公网默认 https://dashscope.aliyuncs.com/api/v1/services/audio/asr/transcription；
    /// 业务空间专属域名形如 https://{WorkspaceId}.cn-beijing.maas.aliyuncs.com/api/v1/services/audio/asr/transcription。
    /// 查询/取消地址按同 host 的 /api/v1/tasks 自动推导。
    /// </summary>
    public string Url { get; set; } =
        "https://dashscope.aliyuncs.com/api/v1/services/audio/asr/transcription";

    /// <summary>业务空间 ID（X-DashScope-WorkSpace 头），可选。</summary>
    public string? WorkspaceId { get; set; }

    /// <summary>轮询间隔。百炼接口限流 20 QPS/账号，长音频建议放宽。</summary>
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromMilliseconds(500);

    /// <summary>等待任务终结的总超时（转写耗时与音频时长相关，默认 10 分钟）。</summary>
    public TimeSpan CompletionTimeout { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>单次 HTTP 请求超时。</summary>
    public TimeSpan HttpTimeout { get; set; } = TimeSpan.FromSeconds(30);
}

/// <summary>
/// 百炼 Fun-ASR 录音文件转写（异步两段式 HTTPS）：
/// POST 提交（X-DashScope-Async: enable）→ GET /api/v1/tasks/{task_id} 轮询 → 下载 transcription_url 结果文件。
/// 适用于 fun-asr、paraformer-v2、qwen-audio-*-asr-flash-filetrans 等模型；
/// Flash 单次同步模型请使用 <see cref="FunAsrFlashFileTranscriber"/>。
///
/// <code>
/// var client = new FunAsrFileTranscriber(new FileTranscriberOptions { ApiKey = "sk-..." });
/// var outputs = await client.TranscribeAsync(new FileTranscriptionRequest {
///     Model = "qwen-audio-3.1-asr-flash-filetrans",   // 或 fun-asr、paraformer-v2
///     FileUrls = ["https://example.com/a.wav"],
/// });
/// foreach (var (subtask, transcription) in outputs)
///     Console.WriteLine(transcription.Transcripts[0].Text);
/// </code>
/// </summary>
public sealed class FunAsrFileTranscriber : IDisposable
{
    private readonly FileTranscriberOptions _options;
    private readonly string _apiKey;
    private readonly Uri _submitUri;
    private readonly string _tasksBase; // {scheme}://{authority}/api/v1/tasks
    private readonly DashScopeHttp _http;

    public FunAsrFileTranscriber(FileTranscriberOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options;
        DashScopeAuth.EnsureDashScopeUrl(options.Url);
        _apiKey = DashScopeAuth.ResolveApiKey(options.ApiKey);
        _submitUri = new Uri(options.Url);
        _tasksBase = $"{_submitUri.Scheme}://{_submitUri.Authority}/api/v1/tasks";
        _http = new DashScopeHttp(options.HttpTimeout);
    }

    /// <summary>提交转写任务（立即返回 task_id，不等待完成）。</summary>
    public async Task<FileTranscriptionSubmission> SubmitAsync(
        FileTranscriptionRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrEmpty(request.Model))
        {
            throw new DashScopeException(DashScopeErrorCode.IllegalParam, "缺少 model。");
        }
        if (request.FileUrls.Count == 0)
        {
            throw new DashScopeException(DashScopeErrorCode.IllegalParam, "缺少 file_urls。");
        }
        if (FunAsrModelRouting.IsFlashFileTransModel(request.Model))
        {
            throw new DashScopeException(
                DashScopeErrorCode.IllegalParam,
                $"模型 {request.Model} 属于 Flash 单次同步协议，请使用 FunAsrFlashFileTranscriber。");
        }
        // qwen-audio-*-asr-flash-streaming / -message 走这里只会被服务端回一句
        // HTTP 400 url error（真机实测），看不出是「用错了客户端类」：在本地先说清楚。
        if (ModelRouting.IsRealtimeTranscriptionModel(request.Model)
            && !FunAsrModelRouting.IsAsyncFileTransModel(request.Model))
        {
            throw new DashScopeException(
                DashScopeErrorCode.IllegalParam,
                $"模型 {request.Model} 只在实时语音识别（task 双工协议）上存在，不做录音文件转写："
                + "本客户端请把 model 换成 qwen-audio-<版本>-asr-flash-filetrans 或 fun-asr / paraformer-v2，"
                + "边说边出字改用 FunAsrSpeechTranscriber。");
        }

        var body = BuildSubmitBody(request);
        var httpRequest = _http.NewRequest(HttpMethod.Post, _submitUri, _apiKey, _options.WorkspaceId);
        httpRequest.Headers.TryAddWithoutValidation("X-DashScope-Async", "enable");
        httpRequest.Content = DashScopeHttp.JsonContent(body);

        var response = await _http.SendAsStringAsync(httpRequest, ct, "提交转写任务")
            .ConfigureAwait(false);
        var node = DashScopeHttp.ParseJson(response)
            ?? throw DashScopeHttp.InvalidResponse("提交转写任务", response);

        var output = node.Prop("output");
        var taskId = output.Prop("task_id").AsString();
        var requestId = node.Prop("request_id").AsString();
        if (output is null || string.IsNullOrEmpty(taskId))
        {
            throw DashScopeHttp.InvalidResponse("提交转写任务（缺少 output.task_id）", response);
        }

        return new FileTranscriptionSubmission
        {
            RequestId = requestId ?? string.Empty,
            TaskId = taskId,
            TaskStatus = FunAsrTaskStatusParser.Parse(output.Prop("task_status").AsString()),
            Raw = node as JsonObject,
        };
    }

    /// <summary>单次查询任务状态。</summary>
    public async Task<FileTranscriptionResult> QueryAsync(string taskId, CancellationToken ct = default)
    {
        var httpRequest = _http.NewRequest(
            HttpMethod.Get, new Uri($"{_tasksBase}/{Uri.EscapeDataString(taskId)}"),
            _apiKey, _options.WorkspaceId);
        var response = await _http.SendAsStringAsync(httpRequest, ct, $"查询任务 {taskId}")
            .ConfigureAwait(false);
        return ParseQueryResponse(response, taskId);
    }

    /// <summary>
    /// 轮询等待任务终结（SUCCEEDED / FAILED）。默认按 <see cref="FileTranscriberOptions.PollInterval"/>
    /// 间隔查询，超过 <see cref="FileTranscriberOptions.CompletionTimeout"/> 抛超时。
    /// </summary>
    public async Task<FileTranscriptionResult> WaitForCompletionAsync(
        string taskId,
        IProgress<FileTranscriptionResult>? status = null,
        TimeSpan? timeout = null,
        TimeSpan? pollInterval = null,
        CancellationToken ct = default)
    {
        var effectiveTimeout = timeout ?? _options.CompletionTimeout;
        var interval = pollInterval ?? _options.PollInterval;
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(effectiveTimeout);

        while (true)
        {
            FileTranscriptionResult result;
            try
            {
                result = await QueryAsync(taskId, timeoutCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new DashScopeException(
                    DashScopeErrorCode.StopTimeout,
                    $"等待任务终结超时（{effectiveTimeout.TotalSeconds:0.#}s），TaskId={taskId}",
                    taskId: taskId);
            }

            status?.Report(result);
            if (result.IsTerminal) return result;
            await Task.Delay(interval, timeoutCts.Token).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// 下载并解析 transcription_url 指向的结果 JSON 文件。
    /// 这个地址是服务端生成的 OSS 预签名 URL，主机不属于百炼网关，因此<b>不带 Authorization</b>：
    /// 把 API Key 发给第三方存储域既没有意义也是泄露面。SDK 身份头（user-agent /
    /// x-dashscope-sdk-client）仍然照发，不含任何机密。
    /// </summary>
    public async Task<TranscriptionFile> DownloadTranscriptionAsync(
        string transcriptionUrl, CancellationToken ct = default)
    {
        var httpRequest = _http.NewRequest(HttpMethod.Get, new Uri(transcriptionUrl), null, null);
        var response = await _http.SendAsStringAsync(httpRequest, ct, "下载转写结果")
            .ConfigureAwait(false);
        var node = DashScopeHttp.ParseJson(response)
            ?? throw DashScopeHttp.InvalidResponse("下载转写结果", response);
        return ParseTranscriptionFile(node);
    }

    /// <summary>
    /// 一站式转写：提交 → 轮询 → 下载所有成功子任务的结果文件。
    /// 整体 FAILED 或全部子任务失败时抛 <see cref="DashScopeException"/>。
    /// </summary>
    public async Task<IReadOnlyList<FileTranscriptionOutput>> TranscribeAsync(
        FileTranscriptionRequest request,
        IProgress<FileTranscriptionResult>? status = null,
        CancellationToken ct = default)
    {
        var submission = await SubmitAsync(request, ct).ConfigureAwait(false);
        var result = await WaitForCompletionAsync(submission.TaskId, status, ct: ct)
            .ConfigureAwait(false);

        if (result.TaskStatus != FunAsrTaskStatus.Succeeded)
        {
            throw new DashScopeException(
                DashScopeErrorCode.HttpServerError,
                $"转写任务未成功：{result.TaskStatus} {result.Message}",
                serverErrorCode: result.Code,
                serverErrorMessage: result.Message,
                taskId: result.TaskId);
        }

        var outputs = new List<FileTranscriptionOutput>();
        DashScopeException? firstError = null;
        foreach (var subtask in result.Results)
        {
            if (subtask.SubtaskStatus == FunAsrTaskStatus.Succeeded && subtask.TranscriptionUrl is not null)
            {
                var file = await DownloadTranscriptionAsync(subtask.TranscriptionUrl, ct)
                    .ConfigureAwait(false);
                outputs.Add(new FileTranscriptionOutput(subtask, file));
            }
            else
            {
                firstError ??= new DashScopeException(
                    DashScopeErrorCode.HttpServerError,
                    $"子任务失败: {subtask.Message ?? subtask.Code ?? subtask.SubtaskStatus.ToString()}",
                    serverErrorCode: subtask.Code,
                    serverErrorMessage: subtask.Message,
                    taskId: result.TaskId);
            }
        }

        if (outputs.Count == 0)
        {
            throw firstError ?? new DashScopeException(
                DashScopeErrorCode.HttpServerError, "任务成功但没有任何子任务结果。", taskId: result.TaskId);
        }
        return outputs;
    }

    /// <summary>取消排队中的任务（仅 PENDING 可取消；其余状态服务端返回 400 UnsupportedOperation）。</summary>
    public async Task CancelTaskAsync(string taskId, CancellationToken ct = default)
    {
        var httpRequest = _http.NewRequest(
            HttpMethod.Post, new Uri($"{_tasksBase}/{Uri.EscapeDataString(taskId)}/cancel"),
            _apiKey, _options.WorkspaceId);
        await _http.SendAsStringAsync(httpRequest, ct, $"取消任务 {taskId}").ConfigureAwait(false);
    }

    internal static string BuildSubmitBody(FileTranscriptionRequest r)
    {
        return JsonBuilder.Build(w =>
        {
            w.WriteStartObject();
            w.WriteString("model", r.Model);
            w.WriteStartObject("input");
            JsonBuilder.StrArray(w, "file_urls", r.FileUrls);
            if (r.Context is { Count: > 0 })
            {
                w.WritePropertyName("context");
                w.WriteStartArray();
                foreach (var c in r.Context) w.WriteRawValue(c.Json);
                w.WriteEndArray();
            }
            w.WriteEndObject();
            // parameters 恒输出（workspace 专属域名下缺失 parameters 会导致识别阶段失败）
            w.WriteStartObject("parameters");
            JsonBuilder.NumArray(w, "channel_id", r.ChannelId ?? new List<int> { 0 });
            JsonBuilder.Str(w, "vocabulary_id", r.VocabularyId);
            JsonBuilder.WeightMap(w, "vocabulary", r.Vocabulary);
            JsonBuilder.StrArray(w, "language_hints", r.LanguageHints);
            JsonBuilder.Str(w, "special_word_filter", r.SpecialWordFilter);
            JsonBuilder.Bool(w, "diarization_enabled", r.DiarizationEnabled);
            if (r.SpeakerCount is { } n && n >= 2) w.WriteNumber("speaker_count", n);
            JsonBuilder.Bool(w, "keep_dialect", r.KeepDialect);
            JsonBuilder.MergeRawObject(w, r.ExtraParametersJson);
            w.WriteEndObject();
            w.WriteEndObject();
        });
    }

    internal static FileTranscriptionResult ParseQueryResponse(string body, string fallbackTaskId)
    {
        var node = DashScopeHttp.ParseJson(body)
            ?? throw DashScopeHttp.InvalidResponse($"查询任务 {fallbackTaskId}", body);
        var output = node.Prop("output")
            ?? throw new DashScopeException(
                DashScopeErrorCode.HttpServerError,
                $"查询任务缺少 output 节点，TaskId={fallbackTaskId}",
                taskId: fallbackTaskId);

        var results = new List<FileTranscriptionSubtask>();
        if (output.Prop("results") is JsonArray arr)
        {
            foreach (var item in arr)
            {
                results.Add(new FileTranscriptionSubtask
                {
                    FileUrl = item.Prop("file_url").AsString() ?? string.Empty,
                    SubtaskStatus = FunAsrTaskStatusParser.Parse(item.Prop("subtask_status").AsString()),
                    TranscriptionUrl = item.Prop("transcription_url").AsString(),
                    Code = item.Prop("code").AsString(),
                    Message = item.Prop("message").AsString(),
                });
            }
        }

        var usage = node.Prop("usage");
        return new FileTranscriptionResult
        {
            RequestId = node.Prop("request_id").AsString(),
            TaskId = output.Prop("task_id").AsString() ?? fallbackTaskId,
            TaskStatus = FunAsrTaskStatusParser.Parse(output.Prop("task_status").AsString()),
            Code = output.Prop("code").AsString(),
            Message = output.Prop("message").AsString(),
            SubmitTime = output.Prop("submit_time").AsString(),
            ScheduledTime = output.Prop("scheduled_time").AsString(),
            EndTime = output.Prop("end_time").AsString(),
            UsageDurationSeconds = usage.Prop("duration").AsLong(),
            Results = results,
            Raw = node as JsonObject,
        };
    }

    internal static TranscriptionFile ParseTranscriptionFile(JsonNode node)
    {
        var properties = node.Prop("properties");
        var channels = new List<int>();
        if (properties.Prop("channels") is JsonArray ch)
        {
            foreach (var c in ch) channels.Add(c.AsInt() ?? 0);
        }

        var transcripts = new List<TranscriptChannel>();
        if (node.Prop("transcripts") is JsonArray arr)
        {
            foreach (var t in arr)
            {
                var sentences = new List<TranscriptSentence>();
                if (t.Prop("sentences") is JsonArray sa)
                {
                    foreach (var s in sa)
                    {
                        var words = new List<TranscriptWord>();
                        if (s.Prop("words") is JsonArray wa)
                        {
                            foreach (var word in wa)
                            {
                                words.Add(new TranscriptWord
                                {
                                    BeginTimeMs = word.Prop("begin_time").AsLong() ?? 0,
                                    EndTimeMs = word.Prop("end_time").AsLong() ?? 0,
                                    Text = word.Prop("text").AsString() ?? string.Empty,
                                    Punctuation = word.Prop("punctuation").AsString() ?? string.Empty,
                                });
                            }
                        }
                        sentences.Add(new TranscriptSentence
                        {
                            BeginTimeMs = s.Prop("begin_time").AsLong() ?? 0,
                            EndTimeMs = s.Prop("end_time").AsLong() ?? 0,
                            Text = s.Prop("text").AsString() ?? string.Empty,
                            SentenceId = s.Prop("sentence_id").AsInt() ?? 0,
                            SpeakerId = s.Prop("speaker_id").AsInt(),
                            Words = words,
                        });
                    }
                }
                transcripts.Add(new TranscriptChannel
                {
                    ChannelId = t.Prop("channel_id").AsInt() ?? 0,
                    ContentDurationMs = t.Prop("content_duration_in_milliseconds").AsLong() ?? 0,
                    Text = t.Prop("text").AsString() ?? string.Empty,
                    Sentences = sentences,
                });
            }
        }

        return new TranscriptionFile
        {
            FileUrl = node.Prop("file_url").AsString() ?? string.Empty,
            Properties = new TranscriptionAudioProperties
            {
                AudioFormat = properties.Prop("audio_format").AsString(),
                Channels = channels,
                OriginalSamplingRate = properties.Prop("original_sampling_rate").AsInt(),
                OriginalDurationMs = properties.Prop("original_duration_in_milliseconds").AsLong(),
            },
            Transcripts = transcripts,
            Raw = node as JsonObject,
        };
    }

    public void Dispose() => _http.Dispose();
}
