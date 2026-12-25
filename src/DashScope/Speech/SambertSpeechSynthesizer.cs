// Copyright (c) Alibaba, Inc. and its affiliates.
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using System.Text.Json.Nodes;
using DashScope.Internal;

namespace DashScope.Speech;

/// <summary>Sambert 字级/音素级时间戳事件参数（result-generated 帧）。</summary>
public sealed class SambertSentenceEventArgs : EventArgs
{
    public SambertSentenceEventArgs(int? beginTimeMs, int? endTimeMs, JsonNode? words, int? billedCharacters)
    {
        BeginTimeMs = beginTimeMs;
        EndTimeMs = endTimeMs;
        Words = words;
        BilledCharacters = billedCharacters;
    }

    /// <summary>句子开始时间（毫秒，payload.output.sentence.begin_time）。</summary>
    public int? BeginTimeMs { get; }

    /// <summary>句子结束时间（毫秒）。</summary>
    public int? EndTimeMs { get; }

    /// <summary>
    /// 字级时间戳数组（sentence.words）。开启 <c>PhonemeTimestampEnabled</c> 后
    /// 每个字元素内再带 phonemes 子数组，原样透出。
    /// </summary>
    public JsonNode? Words { get; }

    /// <summary>
    /// 截止当前累计的计费字符数（payload.usage.characters）。Sambert 按字符计费，
    /// 这一项就是账单口径；收尾后的整段合计看 <see cref="SambertSpeechSynthesizer.Usage"/>。
    /// </summary>
    public int? BilledCharacters { get; }
}

/// <summary><see cref="SambertSpeechSynthesizer"/> 配置。</summary>
public sealed class SambertSynthesizerOptions
{
    /// <summary>百炼 API Key（sk-xxx）。未设置时读取环境变量 DASHSCOPE_API_KEY。</summary>
    public string? ApiKey { get; set; }

    /// <summary>服务地址，固定为百炼推理通道。Sambert 仅支持华北2（北京）地域。</summary>
    public string Url { get; set; } = "wss://dashscope.aliyuncs.com/api-ws/v1/inference";

    /// <summary>业务空间 ID（X-DashScope-WorkSpace 头），可选。</summary>
    public string? WorkspaceId { get; set; }

    /// <summary>
    /// 模型名，如 sambert-zhichu-v1。Sambert 的发音人就是模型名本身，
    /// 报文里没有（也不接受）voice 参数，换音色 = 换模型。
    /// </summary>
    public string Model { get; set; } = "sambert-zhichu-v1";

    /// <summary>输出音频格式：pcm / wav / mp3。不传时服务端默认 wav。</summary>
    public string Format { get; set; } = "wav";

    /// <summary>
    /// 输出采样率（Hz）：8000 / 16000（默认）/ 22050 / 24000。
    /// 48 kHz 发音人（如 sambert-zhichu-v1）传 48000 也可用，不匹配时服务端做升降采样。
    /// </summary>
    public int SampleRate { get; set; } = 16000;

    /// <summary>音量 [0,100]，null 不下发（用服务端默认 50）。</summary>
    public int? Volume { get; set; }

    /// <summary>语速倍率 [0.5,2.0]，null 不下发（用服务端默认 1.0）。</summary>
    public double? Rate { get; set; }

    /// <summary>语调倍率 [0.5,2.0]，null 不下发（用服务端默认 1.0）。</summary>
    public double? Pitch { get; set; }

    /// <summary>字级别时间戳（word_timestamp_enabled）。默认关闭。</summary>
    public bool? WordTimestampEnabled { get; set; }

    /// <summary>
    /// 音素级别时间戳（phoneme_timestamp_enabled）。须与
    /// <see cref="WordTimestampEnabled"/> = true 搭配，单独开启无效。
    /// </summary>
    public bool? PhonemeTimestampEnabled { get; set; }

    /// <summary>逃生通道：JSON 对象文本，属性平铺合并进 payload.parameters。</summary>
    public string? ExtraParametersJson { get; set; }

    /// <summary>WebSocket 建连超时。</summary>
    public TimeSpan ConnectTimeout { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>等待 task-started 超时。</summary>
    public TimeSpan StartTimeout { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// 等待 task-finished 的超时。Sambert 由服务端送完音频自行收尾，长文本按
    /// 约 4 字/秒估：300 字文本约需 75 秒音频，给足余量。
    /// </summary>
    public TimeSpan StopTimeout { get; set; } = TimeSpan.FromSeconds(120);
}

/// <summary>
/// 百炼 Sambert 语音合成（WebSocket，单发式）。待合成文本在 run-task 的
/// <c>payload.input.text</c> 中一次性上行，音频经二进制帧下行；
/// 协议不支持流式追加文本（无 continue-task / finish-task），一段文本一个任务。
///
/// <code>
/// await using var tts = new SambertSpeechSynthesizer(new SambertSynthesizerOptions {
///     Model = "sambert-zhichu-v1", Format = "mp3",
/// });
/// byte[] audio = await tts.SynthesizeAsync("白日依山尽，黄河入海流。");
/// </code>
/// </summary>
public sealed class SambertSpeechSynthesizer : IAsyncDisposable
{
    private readonly SambertSynthesizerOptions _options;
    private TaskProtocolConnection? _connection;
    private int _state; // 0=Created 1=Started 2=Finishing/Finished
    private int _completedRaised;

    /// <summary>已收到 task-started，音频随即开始下行。</summary>
    public event EventHandler? SynthesisStarted;

    /// <summary>下行音频分片（纯字节，按序追加即为完整音频；wav/mp3 仅首帧含文件头）。</summary>
    public event EventHandler<ReadOnlyMemory<byte>>? AudioReceived;

    /// <summary>字级/音素级时间戳（需开启 WordTimestampEnabled / PhonemeTimestampEnabled）。</summary>
    public event EventHandler<SambertSentenceEventArgs>? SentenceTimestamps;

    /// <summary>服务端已送完全部音频（task-finished）。</summary>
    public event EventHandler? SynthesisCompleted;

    /// <summary>任务失败（task-failed 或意外断连）。</summary>
    public event EventHandler<DashScopeErrorEventArgs>? Failed;

    public SambertSpeechSynthesizer(SambertSynthesizerOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options;
        DashScopeAuth.EnsureDashScopeUrl(options.Url);
    }

    /// <summary>本次合成任务 ID（header.task_id，排查用）；Start 之前为 null。</summary>
    public string? TaskId => _connection?.TaskId;

    /// <summary>
    /// 计费回执（task-finished 的 usage）。WaitFinishedAsync / SynthesizeAsync 返回后可用。
    /// Sambert 按字符计费，这里只有 <see cref="SynthesisUsage.Characters"/>。
    /// </summary>
    public SynthesisUsage? Usage { get; private set; }

    /// <summary>
    /// 建立连接，发送携带全文本的 run-task 并等待 task-started。
    /// 一个实例只跑一个任务；再合成一段请新建实例。
    /// </summary>
    public async Task StartAsync(string text, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (string.IsNullOrWhiteSpace(text))
        {
            throw new ArgumentException("待合成文本不能为空。", nameof(text));
        }
        if (Interlocked.CompareExchange(ref _state, 1, 0) != 0)
        {
            throw new DashScopeException(DashScopeErrorCode.StateInvalid,
                $"当前状态不允许 StartAsync（TaskId={TaskId}）。一个实例只跑一个任务。");
        }

        var connection = new TaskProtocolConnection(
            new Uri(_options.Url),
            DashScopeAuth.ResolveApiKey(_options.ApiKey),
            _options.WorkspaceId,
            _options.ConnectTimeout)
        {
            OnResultGenerated = HandleResultGenerated,
            OnBinary = data => AudioReceived?.Invoke(this, data),
            OnFault = args => Failed?.Invoke(this, args),
        };
        _connection = connection;

        try
        {
            await connection.StartAsync(BuildRunTaskPayload(_options, text),
                _options.StartTimeout, ct, streaming: "out").ConfigureAwait(false);
        }
        catch
        {
            Interlocked.Exchange(ref _state, 0);
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
        SynthesisStarted?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// 等待服务端送完音频（task-finished）。Sambert 没有 finish-task 指令——
    /// 文本一次交完，收尾完全由服务端驱动；本方法只是把挂起的收流等完。
    /// 通过 <see cref="StreamAudioAsync"/> / <see cref="SynthesizeAsync"/> 调用时不需要再手动调它。
    /// 返回后 <see cref="Usage"/> 可用（Sambert 按字符计费，usage 只有 characters）。
    /// </summary>
    public async Task WaitFinishedAsync(CancellationToken ct = default)
    {
        var connection = _connection ?? throw new DashScopeException(
            DashScopeErrorCode.StateInvalid, "任务未启动（先 StartAsync）。");
        var payload = await connection.WaitFinishedAsync(_options.StopTimeout, ct).ConfigureAwait(false);
        Usage = CosyVoiceSpeechSynthesizer.ParseUsage(payload);
        RaiseSynthesisCompleted();
    }

    /// <summary>
    /// 立即终止：直接断开 WebSocket，不发协议帧、不产生任何事件。幂等。
    /// 若此时有另一处 <see cref="WaitFinishedAsync"/> 在等，它会以「任务已取消」结束。
    /// </summary>
    public Task CancelAsync()
    {
        return _connection?.CancelAsync() ?? Task.CompletedTask;
    }

    /// <summary>
    /// 便捷方法：一次提交整段文本，按序返回下行音频分片，收到 task-finished 后结束。
    /// </summary>
    public async IAsyncEnumerable<ReadOnlyMemory<byte>> StreamAudioAsync(
        string text, [EnumeratorCancellation] CancellationToken ct = default)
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
            await StartAsync(text, ct).ConfigureAwait(false);
            // 服务端送完音频自己发 task-finished；这里并发等它，失败要能透出来
            _ = WaitFinishedGuardedAsync(ct);

            while (true)
            {
                var read = await channel.Reader.WaitToReadAsync(ct).ConfigureAwait(false);
                if (!read) break;
                while (channel.Reader.TryRead(out var chunk)) yield return chunk;
                if (completed.Task.IsCompleted) break;
            }
            if (failure is not null) throw failure;
            yield break;
        }
        finally
        {
            AudioReceived -= OnAudio;
            SynthesisCompleted -= OnDone;
            Failed -= OnFailed;
        }

        async Task WaitFinishedGuardedAsync(CancellationToken token)
        {
            try
            {
                await WaitFinishedAsync(token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                failure ??= ex as DashScopeException
                    ?? new DashScopeException(DashScopeErrorCode.NetworkError, ex.Message, innerException: ex);
                completed.TrySetResult();
            }
            finally
            {
                // 成功路径也必须闭合写端：reader 停在 WaitToReadAsync 上时，
                // 光靠 completed 标志叫不醒它（第一版就在这儿把整个收流挂死）。
                channel.Writer.TryComplete();
            }
        }
    }

    /// <summary>便捷方法：一次提交整段文本，返回完整音频字节。</summary>
    public async Task<byte[]> SynthesizeAsync(string text, CancellationToken ct = default)
    {
        using var ms = new MemoryStream();
        await foreach (var chunk in StreamAudioAsync(text, ct).ConfigureAwait(false))
        {
            ms.Write(chunk.Span);
        }
        return ms.ToArray();
    }

    private void HandleResultGenerated(JsonObject? payload)
    {
        var handler = SentenceTimestamps;
        if (handler is null) return;
        var sentence = payload.Prop("output").Prop("sentence");
        handler(this, new SambertSentenceEventArgs(
            sentence.Prop("begin_time").AsInt(),
            sentence.Prop("end_time").AsInt(),
            sentence.Prop("words"),
            payload.Prop("usage").Prop("characters").AsInt()));
    }

    private void RaiseSynthesisCompleted()
    {
        if (Interlocked.CompareExchange(ref _completedRaised, 1, 0) == 0)
            SynthesisCompleted?.Invoke(this, EventArgs.Empty);
    }

    internal static JsonObject BuildRunTaskPayload(SambertSynthesizerOptions o, string text)
    {
        var json = JsonBuilder.Build(w =>
        {
            w.WriteStartObject();
            w.WriteString("task_group", "audio");
            w.WriteString("task", "tts");
            w.WriteString("function", "SpeechSynthesizer");
            w.WriteString("model", o.Model);
            w.WriteStartObject("input");
            w.WriteString("text", text); // Sambert 唯一允许的送文本位置：run-task 一次性全量
            w.WriteEndObject();
            w.WriteStartObject("parameters");
            w.WriteString("text_type", "PlainText"); // 协议固定值
            w.WriteString("format", o.Format);
            w.WriteNumber("sample_rate", o.SampleRate);
            if (o.Volume is { } vol && vol >= 0) w.WriteNumber("volume", vol);
            if (o.Rate is { } rate && rate > 0) w.WriteNumber("rate", rate);
            if (o.Pitch is { } pitch && pitch > 0) w.WriteNumber("pitch", pitch);
            w.WriteBoolean("word_timestamp_enabled", o.WordTimestampEnabled ?? false);
            w.WriteBoolean("phoneme_timestamp_enabled", o.PhonemeTimestampEnabled ?? false);
            JsonBuilder.MergeRawObject(w, o.ExtraParametersJson);
            w.WriteEndObject();
            w.WriteEndObject();
        });
        return JsonNode.Parse(json)!.AsObject();
    }

    /// <summary>释放本次任务的连接；收尾完成或取消之后再调用是安全的。</summary>
    public async ValueTask DisposeAsync()
    {
        var connection = _connection;
        if (connection is null) return;
        await connection.DisposeAsync().ConfigureAwait(false);
    }
}
