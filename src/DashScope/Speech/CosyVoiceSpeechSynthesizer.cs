// Copyright (c) Alibaba, Inc. and its affiliates.
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using System.Text.Json.Nodes;
using DashScope.Internal;

namespace DashScope.Speech;

/// <summary>合成句子进度阶段。</summary>
public enum SynthesisSentencePhase
{
    /// <summary>一句开始合成（sentence-begin）。</summary>
    Begin,
    /// <summary>句子合成过程中（sentence-synthesis）。</summary>
    Synthesis,
    /// <summary>一句合成完毕（sentence-end，携带计费字符数）。</summary>
    End,
}

/// <summary>
/// 合成计费回执（task-finished 的 usage 原样透出）。<br/>
/// qwen-audio-*-tts-* 线按 <b>token</b> 计费：回执含 <see cref="InputTokens"/> /
/// <see cref="OutputTokens"/> / <see cref="TotalTokens"/>（同时附 <see cref="Characters"/> 计数）；
/// cosyvoice-* 与 Sambert 回执只有 <see cref="Characters"/>，按字符计费。
/// 合成完成后从两路合成类（CosyVoice / Sambert）的 <c>Usage</c> 属性读取。
/// </summary>
public sealed class SynthesisUsage
{
    /// <summary>输入 token 数（qwen-audio 线回执附带；cosyvoice / Sambert 为 null）。</summary>
    public int? InputTokens { get; init; }

    /// <summary>输出 token 数（qwen-audio 线回执附带；cosyvoice / Sambert 为 null）。</summary>
    public int? OutputTokens { get; init; }

    /// <summary>总 token 数（qwen-audio 线的计费口径）。</summary>
    public int? TotalTokens { get; init; }

    /// <summary>字符数。cosyvoice / Sambert 的计费口径；qwen-audio 线仅作附带计数。</summary>
    public int? Characters { get; init; }

    public override string ToString()
    {
        var s = Characters is { } c ? $"字符 {c}" : null;
        if (InputTokens is { } i && OutputTokens is { } o && TotalTokens is { } t)
            s += (s is null ? "" : "，") + $"token {i}+{o}={t}";
        return s ?? "无计费回执";
    }
}

/// <summary>合成句子进度事件参数。</summary>
public sealed class SynthesisSentenceEventArgs : EventArgs
{
    public SynthesisSentenceEventArgs(
        SynthesisSentencePhase phase, int sentenceIndex, string? originalText,
        string? normalizedText, int? billedCharacters, JsonNode? words)
    {
        Phase = phase;
        SentenceIndex = sentenceIndex;
        OriginalText = originalText;
        NormalizedText = normalizedText;
        BilledCharacters = billedCharacters;
        Words = words;
    }

    /// <summary>阶段，对应 payload.output.type。</summary>
    public SynthesisSentencePhase Phase { get; }

    /// <summary>句子序号，从 0 开始（payload.output.sentence.index）。</summary>
    public int SentenceIndex { get; }

    /// <summary>原始文本（begin/end 帧携带）。</summary>
    public string? OriginalText { get; }

    /// <summary>归一化（数字/符号展开）后的文本。</summary>
    public string? NormalizedText { get; }

    /// <summary>
    /// 本句计费字符数，仅 sentence-end 携带。
    /// 注意：qwen-audio-*-tts-* 按 token 计费，这里的字符数只是附带计数——
    /// token 用量请看合成完成后的 <see cref="CosyVoiceSpeechSynthesizer.Usage"/>。
    /// </summary>
    public int? BilledCharacters { get; }

    /// <summary>字级时间戳数组（word_timestamp_enabled=true 且模型支持时非空）。</summary>
    public JsonNode? Words { get; }
}

/// <summary><see cref="CosyVoiceSpeechSynthesizer"/> 配置。</summary>
public sealed class CosyVoiceSynthesizerOptions
{
    /// <summary>百炼 API Key（sk-xxx）。未设置时读取环境变量 DASHSCOPE_API_KEY。</summary>
    public string? ApiKey { get; set; }

    /// <summary>服务地址，固定为百炼推理通道。</summary>
    public string Url { get; set; } = "wss://dashscope.aliyuncs.com/api-ws/v1/inference";

    /// <summary>业务空间 ID（X-DashScope-WorkSpace 头），可选。</summary>
    public string? WorkspaceId { get; set; }

    /// <summary>
    /// 模型名，如 qwen-audio-3.1-tts-flash、cosyvoice-v2。
    /// 音色表按模型线走，换模型必须同时换 <see cref="Voice"/>，否则服务端报
    /// <c>Engine error [411]</c>（qwen-audio 线）或 <c>418</c>（cosyvoice 线）。
    /// </summary>
    public string Model { get; set; } = "qwen-audio-3.1-tts-flash";

    /// <summary>
    /// 发音人音色，须与 <see cref="Model"/> 同线：qwen-audio-3.1-tts-* 用带 <c>_v3.1</c>
    /// 后缀的音色（如 longanfengyue_v3.1），cosyvoice-v2 用 <c>longxiaochun_v2</c>。
    /// </summary>
    public string Voice { get; set; } = "longanfengyue_v3.1";

    /// <summary>输出音频格式：pcm / wav / mp3 / opus。建议显式指定。</summary>
    public string Format { get; set; } = "pcm";

    /// <summary>输出采样率：8000/16000/22050/24000/44100/48000。</summary>
    public int SampleRate { get; set; } = 22050;

    /// <summary>音量 [0,100]，null 不下发（用服务端默认）。</summary>
    public int? Volume { get; set; }

    /// <summary>语速倍率 [0.5,2.0]。</summary>
    public double? Rate { get; set; }

    /// <summary>音调倍率 [0.5,2.0]。</summary>
    public double? Pitch { get; set; }

    /// <summary>码率 kbps [6,510]，仅 opus（及 mp3）格式有效。</summary>
    public int? BitRate { get; set; }

    /// <summary>随机种子 [0,65535]，同参数同 seed 结果可复现。</summary>
    public int? Seed { get; set; }

    /// <summary>是否解析 SSML 文本。流式 send 路径不支持 SSML，一次性整段合成时才建议开启。</summary>
    public bool? EnableSsml { get; set; }

    /// <summary>字级别时间戳。</summary>
    public bool? WordTimestampEnabled { get; set; }

    /// <summary>目标语言，如 ["zh"]。裸字符串无效，必须数组。</summary>
    public IList<string>? LanguageHints { get; set; }

    /// <summary>指令控制文本（方言/情感/角色等，视模型支持）。</summary>
    public string? Instruction { get; set; }

    /// <summary>嵌入 AIGC 隐性标识（wav/mp3/opus 生效）。</summary>
    public bool? EnableAigcTag { get; set; }

    /// <summary>AIGC 传播者标识，仅 EnableAigcTag=true 时下发。</summary>
    public string? AigcPropagator { get; set; }

    /// <summary>AIGC 传播行为标识，仅 EnableAigcTag=true 时下发。</summary>
    public string? AigcPropagateId { get; set; }

    /// <summary>文本热修复配置（JSON 对象文本：pronunciation 自定义发音 + replace 文本替换）。</summary>
    public string? HotFixJson { get; set; }

    /// <summary>合成前过滤 Markdown 符号。</summary>
    public bool? EnableMarkdownFilter { get; set; }

    /// <summary>逃生通道：JSON 对象文本，属性平铺合并进 payload.parameters。</summary>
    public string? ExtraParametersJson { get; set; }

    /// <summary>WebSocket 建连超时。</summary>
    public TimeSpan ConnectTimeout { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>等待 task-started 超时。</summary>
    public TimeSpan StartTimeout { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>StopAsync 等待 task-finished 的超时（真毫秒语义，修正 C++ SDK 按秒等待的缺陷）。</summary>
    public TimeSpan StopTimeout { get; set; } = TimeSpan.FromSeconds(10);
}

/// <summary>
/// 百炼 CosyVoice 流式语音合成（WebSocket 双工）。文本经 continue-task 分片上行，
/// 音频经二进制帧下行。
///
/// <code>
/// using var tts = new CosyVoiceSpeechSynthesizer(new CosyVoiceSynthesizerOptions {
///     ApiKey = "sk-...", Model = "qwen-audio-3.1-tts-flash", Voice = "longanfengyue_v3.1", Format = "wav",
/// });
/// await using var audio = tts.StreamAudioAsync(["今天天气不错", "适合出门走走"]);
/// await foreach (var chunk in audio) fileStream.Write(chunk);
/// </code>
/// </summary>
public sealed class CosyVoiceSpeechSynthesizer : IAsyncDisposable
{
    private readonly CosyVoiceSynthesizerOptions _options;
    private readonly TaskProtocolConnection _connection;
    private int _state; // 0=Created 1=Started 2=Stopping/Stopped
    // 与 FunAsrSpeechTranscriber.Completed 同一条规矩：终态事件只发一次，
    // 重复 StopAsync（以及 Stop 之后再 CancelSynthesisKeepConnection）都不重放。
    private int _synthesisCompletedRaised;

    /// <summary>已收到 task-started，此后可以 send 文本。</summary>
    public event EventHandler? SynthesisStarted;

    /// <summary>下行音频分片（纯字节，按序追加即为完整音频；wav/mp3 仅首帧含文件头）。</summary>
    public event EventHandler<ReadOnlyMemory<byte>>? AudioReceived;

    /// <summary>句子合成进度（begin / synthesis / end）。</summary>
    public event EventHandler<SynthesisSentenceEventArgs>? SentenceProgress;

    /// <summary>全部音频下发完毕（task-finished）。StopAsync 返回前必然已触发。</summary>
    public event EventHandler? SynthesisCompleted;

    /// <summary>任务失败（task-failed 或意外断连）。</summary>
    public event EventHandler<DashScopeErrorEventArgs>? Failed;

    public CosyVoiceSpeechSynthesizer(CosyVoiceSynthesizerOptions options)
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
            OnBinary = data => AudioReceived?.Invoke(this, data),
            OnFault = args => Failed?.Invoke(this, args),
        };
    }

    /// <summary>本次合成任务 ID（header.task_id，排查用）。</summary>
    public string TaskId => _connection.TaskId;

    /// <summary>
    /// 计费回执（task-finished 的 usage）。StopAsync / SynthesizeAsync 返回后可用；
    /// 未收尾或服务端未回 usage 时为 null。qwen-audio 线按 token 计费看这里，
    /// cosyvoice 线看 <see cref="SynthesisUsage.Characters"/>。
    /// </summary>
    public SynthesisUsage? Usage { get; private set; }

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
        SynthesisStarted?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// 上送一段待合成文本（continue-task + payload.input.text）。
    /// 须在 StartAsync 成功后调用；服务端自行按标点切句并提前开始合成。
    /// </summary>
    public Task SendTextAsync(string text, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (_state != 1)
        {
            throw new DashScopeException(DashScopeErrorCode.StateInvalid,
                "合成任务未就绪（需 StartAsync 成功后、StopAsync 之前送文本）。");
        }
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
            w.WriteString("text", text);
            w.WriteEndObject();
            w.WriteEndObject();
            w.WriteEndObject();
        });
        return _connection.SendTextAsync(frame, ct);
    }

    /// <summary>
    /// 正常收尾：发送 finish-task，等待剩余音频下发完毕（task-finished）后返回。
    /// 重复调用是安全的：第二次不再发协议帧，直接复用同一次 task-finished 的结果返回，
    /// 且 <see cref="SynthesisCompleted"/> 不会再触发一次。
    /// </summary>
    public async Task StopAsync(CancellationToken ct = default)
    {
        if (_state != 1 && _state != 2)
        {
            throw new DashScopeException(DashScopeErrorCode.StateInvalid,
                $"当前状态不允许 StopAsync（TaskId={TaskId}）。");
        }
        Interlocked.Exchange(ref _state, 2);
        var payload = await _connection.FinishAsync(inputDirective: null, _options.StopTimeout, ct)
            .ConfigureAwait(false);
        Usage = ParseUsage(payload);
        RaiseSynthesisCompleted();
    }

    /// <summary>
    /// 协议层取消当前合成但保留连接（finish-task + input.directive=cancel），等待 task-finished。
    /// </summary>
    public async Task CancelSynthesisKeepConnectionAsync(CancellationToken ct = default)
    {
        var payload = await _connection.FinishAsync("cancel", _options.StopTimeout, ct).ConfigureAwait(false);
        Usage = ParseUsage(payload);
        RaiseSynthesisCompleted();
    }

    /// <summary>
    /// 立即终止：直接断开 WebSocket，不发协议帧、不产生任何事件。
    /// 幂等（重复调用、收尾之后再调用都不抛）；本端主动取消也不触发 <see cref="Failed"/>。
    /// 若此时有另一处 <see cref="StopAsync"/> 正在等 task-finished，它会以
    /// 240069「任务已取消。」结束——<c>StopAsync</c> 与 <c>CancelAsync</c> 不该并发调用。
    /// </summary>
    public Task CancelAsync()
    {
        return _connection.CancelAsync();
    }

    private void RaiseSynthesisCompleted()
    {
        if (Interlocked.CompareExchange(ref _synthesisCompletedRaised, 1, 0) == 0)
            SynthesisCompleted?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>把 task-finished 的 usage 原样解析成 SynthesisUsage（缺失返回 null）。</summary>
    internal static SynthesisUsage? ParseUsage(JsonObject? finishedPayload)
    {
        var usage = finishedPayload.Prop("usage");
        if (usage is null) return null;
        var u = new SynthesisUsage
        {
            InputTokens = usage.Prop("input_tokens").AsInt(),
            OutputTokens = usage.Prop("output_tokens").AsInt(),
            TotalTokens = usage.Prop("total_tokens").AsInt(),
            Characters = usage.Prop("characters").AsInt(),
        };
        return u.InputTokens is null && u.OutputTokens is null && u.TotalTokens is null && u.Characters is null
            ? null : u;
    }

    /// <summary>
    /// 便捷方法：流式合成多段文本，按序返回音频分片，收到 task-finished 后结束。
    /// sendInterval 为相邻分片的推送间隔（默认 200ms，模拟真实流式输入节奏；传 TimeSpan.Zero 则立即全部发送）。
    /// </summary>
    public async IAsyncEnumerable<ReadOnlyMemory<byte>> StreamAudioAsync(
        IEnumerable<string> segments,
        TimeSpan? sendInterval = null,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        var channel = Channel.CreateUnbounded<ReadOnlyMemory<byte>>();
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        DashScopeException? failure = null;

        void OnAudio(object? _, ReadOnlyMemory<byte> data) => channel.Writer.TryWrite(data);
        void OnDone(object? _, EventArgs __) => completed.TrySetResult();
        void OnFailed(object? _, DashScopeErrorEventArgs e)
        {
            failure = e.InnerException as DashScopeException
                ?? new DashScopeException(e.Code, e.ServerErrorMessage ?? "合成失败。",
                    serverErrorCode: e.ServerErrorCode, taskId: e.TaskId);
            completed.TrySetResult();
            channel.Writer.TryComplete();
        }

        AudioReceived += OnAudio;
        SynthesisCompleted += OnDone;
        Failed += OnFailed;
        try
        {
            await StartAsync(ct).ConfigureAwait(false);
            var runTask = RunSenderAsync(segments, sendInterval ?? TimeSpan.FromMilliseconds(200), ct);

            while (true)
            {
                var read = await channel.Reader.WaitToReadAsync(ct).ConfigureAwait(false);
                if (!read) break;
                while (channel.Reader.TryRead(out var chunk)) yield return chunk;
                if (completed.Task.IsCompleted) break;
            }
            await runTask.ConfigureAwait(false);
            if (failure is not null) throw failure;
            yield break;
        }
        finally
        {
            AudioReceived -= OnAudio;
            SynthesisCompleted -= OnDone;
            Failed -= OnFailed;
        }

        async Task RunSenderAsync(IEnumerable<string> segs, TimeSpan interval, CancellationToken token)
        {
            try
            {
                foreach (var seg in segs)
                {
                    await SendTextAsync(seg, token).ConfigureAwait(false);
                    if (interval > TimeSpan.Zero) await Task.Delay(interval, token).ConfigureAwait(false);
                }
                await StopAsync(token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                failure ??= ex as DashScopeException
                    ?? new DashScopeException(DashScopeErrorCode.NetworkError, ex.Message, innerException: ex);
            }
            finally
            {
                channel.Writer.TryComplete();
            }
        }
    }

    /// <summary>便捷方法：一次性合成多段文本，返回拼接后的完整音频字节。</summary>
    public async Task<byte[]> SynthesizeAsync(
        IEnumerable<string> segments, TimeSpan? sendInterval = null, CancellationToken ct = default)
    {
        using var ms = new MemoryStream();
        await foreach (var chunk in StreamAudioAsync(segments, sendInterval, ct).ConfigureAwait(false))
        {
            ms.Write(chunk.Span);
        }
        return ms.ToArray();
    }

    private void HandleResultGenerated(JsonObject? payload)
    {
        var output = payload.Prop("output");
        var type = output.Prop("type").AsString();
        if (type is null) return;

        var phase = type switch
        {
            "sentence-begin" => SynthesisSentencePhase.Begin,
            "sentence-synthesis" => SynthesisSentencePhase.Synthesis,
            "sentence-end" => SynthesisSentencePhase.End,
            _ => (SynthesisSentencePhase?)null,
        };
        if (phase is null) return;

        var sentence = output.Prop("sentence");
        var handler = SentenceProgress;
        if (handler is null) return;
        handler(this, new SynthesisSentenceEventArgs(
            phase.Value,
            sentence.Prop("index").AsInt() ?? 0,
            output.Prop("original_text").AsString(),
            output.Prop("normalized_text").AsString(),
            phase == SynthesisSentencePhase.End ? payload.Prop("usage").Prop("characters").AsInt() : null,
            sentence.Prop("words")));
    }

    internal static JsonObject BuildRunTaskPayload(CosyVoiceSynthesizerOptions o)
    {
        var json = JsonBuilder.Build(w =>
        {
            w.WriteStartObject();
            w.WriteString("task_group", "audio");
            w.WriteString("task", "tts");
            w.WriteString("function", "SpeechSynthesizer");
            w.WriteString("model", o.Model);
            w.WriteStartObject("input");
            w.WriteEndObject();
            w.WriteStartObject("parameters");
            w.WriteString("text_type", "PlainText"); // 协议固定值
            w.WriteString("voice", o.Voice);
            w.WriteString("format", o.Format);
            w.WriteNumber("sample_rate", o.SampleRate);
            if (o.Volume is { } vol && vol >= 0) w.WriteNumber("volume", vol);
            if (o.Rate is { } rate && rate > 0) w.WriteNumber("rate", rate);
            if (o.Pitch is { } pitch && pitch > 0) w.WriteNumber("pitch", pitch);
            if (o.BitRate is { } bitRate && bitRate > 0) w.WriteNumber("bit_rate", bitRate);
            if (o.Seed is { } seed && seed >= 0) w.WriteNumber("seed", seed);
            w.WriteBoolean("enable_ssml", o.EnableSsml ?? false);
            w.WriteBoolean("word_timestamp_enabled", o.WordTimestampEnabled ?? false);
            JsonBuilder.StrArray(w, "language_hints", o.LanguageHints);
            JsonBuilder.Str(w, "instruction", o.Instruction);
            w.WriteBoolean("enable_aigc_tag", o.EnableAigcTag ?? false);
            if (o.EnableAigcTag == true)
            {
                JsonBuilder.Str(w, "aigc_propagator", o.AigcPropagator);
                JsonBuilder.Str(w, "aigc_propagate_id", o.AigcPropagateId);
            }
            JsonBuilder.Raw(w, "hot_fix", o.HotFixJson);
            w.WriteBoolean("enable_markdown_filter", o.EnableMarkdownFilter ?? false);
            JsonBuilder.MergeRawObject(w, o.ExtraParametersJson);
            w.WriteEndObject();
            w.WriteEndObject();
        });
        return JsonNode.Parse(json)!.AsObject();
    }

    public async ValueTask DisposeAsync() => await _connection.DisposeAsync().ConfigureAwait(false);
}
