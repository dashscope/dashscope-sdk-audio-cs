// Copyright (c) Alibaba, Inc. and its affiliates.
using System.Globalization;
using System.Text.Json.Nodes;
using DashScope;
using DashScope.Qwen;
using DashScope.Speech;
using DashScope.Transcription;

namespace DashScope.Samples;

/// <summary>
/// 百炼(DashScope) C# SDK 示例 CLI —— 8 项能力各一条命令；与官方 C++ 端侧 SDK 的
/// 6 个 DashScope 示例一一对应（asr / tts / filetrans / flash / chat / translate），
/// 另加 sambert（Sambert 单发合成）、live（Qwen-Audio-Live 全双工会话）与 models（真机验证清单）。
/// API Key 通过 --apikey 或环境变量 DASHSCOPE_API_KEY 提供。
/// </summary>
internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        if (args.Length == 0 || args[0] is "--help" or "-h" or "help")
        {
            Usage(null);
            return args.Length == 0 ? 1 : 0;
        }

        var command = args[0];

        // dashscope <command> --help：客户最容易先试这个，不该掉进"缺参数 → 堆栈"
        if (args.AsSpan(1).IndexOfAny("--help", "-h") >= 0)
        {
            Usage(command);
            return 0;
        }

        var opt = SampleOptions.Parse(args.AsSpan(1).ToArray());

        try
        {
            return command switch
            {
                "asr" => await RunAsrAsync(opt),
                "tts" => await RunTtsAsync(opt),
                "sambert" => await RunSambertAsync(opt),
                "filetrans" => await RunFileTransAsync(opt),
                "flash" => await RunFlashAsync(opt),
                "chat" => await RunChatAsync(opt),
                "live" => await RunLiveAsync(opt),
                "translate" => await RunTranslateAsync(opt),
                "models" => ShowModels(opt),
                _ => Unknown(command),
            };
        }
        catch (ArgumentException ex)
        {
            // 缺参数/取值非法属于用法问题，给一行提示就够了，甩堆栈只会让客户以为 SDK 出错
            Console.Error.WriteLine($"用法有误：{ex.Message}");
            Console.Error.WriteLine($"看选项：dashscope {command} --help");
            return 1;
        }
        catch (DashScopeException ex)
        {
            Console.Error.WriteLine($"DashScope 错误 Code={ex.Code} ServerCode={ex.ServerErrorCode ?? "-"} " +
                $"TaskId={ex.TaskId ?? ex.RequestId ?? "-"}: {ex.Message}");
            return 1;
        }
        catch (OperationCanceledException)
        {
            Console.Error.WriteLine("已取消。");
            return 2;
        }
    }

    private static int Unknown(string command)
    {
        Console.Error.WriteLine($"未知命令: {command}");
        Usage(null);
        return 1;
    }

    // ---------------- asr: Fun-ASR 实时语音识别（WebSocket） ----------------

    private static async Task<int> RunAsrAsync(SampleOptions opt)
    {
        var audioPath = RequireFile(opt, "audio");
        var sampleRate = (int)opt.GetInt("sample-rate", 16000);
        var model = opt.Get("model", DefaultModel("asr"));
        var intermediate = opt.GetTri("intermediate");

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

        await using var asr = new FunAsrSpeechTranscriber(new FunAsrTranscriberOptions
        {
            ApiKey = opt.Get("apikey"),
            Url = opt.Get("url", "wss://dashscope.aliyuncs.com/api-ws/v1/inference"),
            Model = model,
            SampleRate = sampleRate,
            Format = opt.Get("format", "pcm"),
            MaxSentenceSilence = (int?)opt.GetInt("max-sentence-silence", -1) is var ms && ms > 0 ? ms : null,
            // 不给 --intermediate 就不下发：qwen-audio-3.1-asr-flash-message 默认一条中间结果
            // 都不发，只有显式 1 才有；streaming 与 fun-asr-realtime 则一直发（真机实测）
            IntermediateResultEnabled = intermediate,
        });

        asr.SentenceBegin += (_, _) => Console.WriteLine("[句子开始]");
        asr.PartialResult += (_, e) => Console.WriteLine($"[中间] {e.Sentence.Text}");
        asr.SentenceEnd += (_, e) => Console.WriteLine($"[定稿 #{e.Sentence.SentenceId} " +
            $"{e.Sentence.BeginTimeMs}-{e.Sentence.EndTimeMs}ms] {e.Sentence.Text}");
        asr.Failed += (_, e) => Console.Error.WriteLine($"[错误] {e}");

        Console.WriteLine("连接中 ...");
        if (model.EndsWith("-message", StringComparison.Ordinal) && intermediate is null)
            Console.WriteLine("提示：该模型默认不下发中间结果（只有定稿）。要边说边出字加 --intermediate 1，" +
                "或改用默认的 qwen-audio-3.1-asr-flash-streaming。");

        await asr.StartAsync(cts.Token);
        Console.WriteLine($"task-started, TaskId={asr.TaskId}，按 20ms/帧 推送 {audioPath} ...");

        await using var pcm = File.OpenRead(audioPath);
        int frameBytes = sampleRate / 1000 * 20 * 2; // 16bit 单声道 20ms
        var buffer = new byte[frameBytes];
        int read;
        while ((read = await pcm.ReadAsync(buffer, cts.Token)) > 0)
        {
            await asr.SendAudioAsync(buffer.AsMemory(0, read), cts.Token);
            await Task.Delay(20, cts.Token);
        }
        // 补 800ms 静音帮助服务端 VAD 判尾：一帧就是 20ms 的块，发 40 帧。
        // 别把 800ms 整块发 40 次（那样等于推入 32 秒静音：实时识别按音频时长计费，
        // 而且 qwen-audio-3.1-asr-flash-message 会因此多吐两条空定稿，真机实测复现）。
        await pcm.DisposeAsync();
        var silence = new byte[frameBytes];
        for (int i = 0; i < 40; i++)
        {
            await asr.SendAudioAsync(silence, cts.Token);
            await Task.Delay(20, cts.Token);
        }

        await asr.StopAsync(cts.Token);
        Console.WriteLine("识别完成。");
        return 0;
    }

    // ---------------- tts: CosyVoice 流式语音合成（WebSocket） ----------------

    private static async Task<int> RunTtsAsync(SampleOptions opt)
    {
        var text = opt.Require("text");
        var output = opt.Get("output", "tts_out.bin");
        var split = opt.Get("split", "|");
        var segments = text.Split(split, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

        var ttsModel = opt.Get("model", DefaultModel("tts"));
        // Sambert 名字看着也像合成模型，但它只认 streaming=out 的单发式方言；
        // 按这里的 duplex 方言硬调，服务端回 InvalidParameter「Request text is invalid!」。
        // 与其让客户拿一句看不懂的报错去查网关，不如在这里说清楚。
        if (ModelRouting.IsSambertModel(ttsModel))
        {
            Console.Error.WriteLine("Sambert 不走 tts 的流式方言：文本必须在 run-task 里一次交完。");
            Console.Error.WriteLine("请改用：dashscope sambert --text \"…\" --output out.wav --model " + ttsModel);
            return 1;
        }
        // 音色表按模型线走：不显式给 --voice 时按模型补一个配套音色，
        // 否则服务端只会回 Engine error [411] / [418]
        var ttsVoice = opt.Get("voice", DefaultVoiceFor(ttsModel));

        // qwen-audio-3.1-tts-next 是 Audiogen（一次生成人声+音效+环境音+BGM），
        // 生成脚本读 parameters.text_prompt，不读 input.text —— 实测把 text_prompt 放进
        // input 仍然报「text_prompt must not be empty」，放 parameters 才认。
        // 不给 --text-prompt 而模型是 next 时，就用 --text 原文当脚本（两者内容不一致时
        // 输出会掺进 input.text 的痕迹，所以默认让它们一致最稳）。
        var isAudiogen = ttsModel.EndsWith("-tts-next", StringComparison.Ordinal);
        var ttsRate = (int)opt.GetInt("sample-rate", 22050);
        var textPrompt = opt.Get("text-prompt") ?? (isAudiogen ? text : null);
        string? extraParameters = textPrompt is null
            ? null
            : new JsonObject { ["text_prompt"] = textPrompt }.ToJsonString();
        await using var tts = new CosyVoiceSpeechSynthesizer(new CosyVoiceSynthesizerOptions
        {
            ApiKey = opt.Get("apikey"),
            Model = ttsModel,
            Voice = ttsVoice,
            Format = opt.Get("format", "pcm"),
            SampleRate = ttsRate,
            ExtraParametersJson = extraParameters,
            // Audiogen 一次要生成整段声景（实测 16s 音频、23s 出完，也可能迟迟不回 task-finished），
            // 默认 30s 的收尾超时太紧，这里给它放宽到 180s。
            StopTimeout = textPrompt is null
                ? TimeSpan.FromSeconds(30)
                : TimeSpan.FromSeconds((int)opt.GetInt("stop-timeout", 180)),
        });

        tts.SentenceProgress += (_, e) => Console.WriteLine(
            $"[{e.Phase} #{e.SentenceIndex}] {e.OriginalText ?? ""}" +
            (e.BilledCharacters is { } c ? $"（计费 {c} 字符）" : ""));

        long total = 0;
        await using var file = File.Create(output);
        try
        {
            var audio = tts.StreamAudioAsync(segments, TimeSpan.FromMilliseconds(200), cts.Token);
            await foreach (var chunk in audio)
            {
                await file.WriteAsync(chunk, cts.Token);
                total += chunk.Length;
            }
        }
        catch (DashScopeException ex) when (ex.Code == DashScopeErrorCode.StopTimeout && total > 0)
        {
            // qwen-audio-3.1-tts-next 实测 9 次里只有 3 次回 task-finished，其余 6 次音频
            // 已经发完、就是不等收尾帧。这时候把退出码置 1 会让脚本把一份好文件当失败丢掉，
            // 所以这里明确报「拿到了多少音频 + 服务端没确认」，交给你判断，而不是替你失败。
            Console.Error.WriteLine(
                $"警告：已收到 {total} 字节（≈{total / (ttsRate * 2.0):F1}s 音频）并写入 {output}，"
                + "但没等到 task-finished（qwen-audio-3.1-tts-next 实测常见）。");
            Console.Error.WriteLine($"      服务端原话：{ex.Message}");
            Console.Error.WriteLine("      请按播放器实际长度取用；音频不完整时请把 --stop-timeout 放大再试。");
            return 0;
        }

        Console.WriteLine($"合成完毕：{segments.Length} 段文本 → {output}（{total} 字节）" +
            $"，model={ttsModel} voice={ttsVoice}。");
        if (tts.Usage is { } usage) Console.WriteLine($"计费：{usage}");
        Console.WriteLine("提示：format=pcm 时请自行补 WAV 头播放；mp3/opus 请按流式播放，本 SDK 不含本地解码。");
        return 0;
    }

    // ---------------- sambert: Sambert 语音合成（WebSocket 单发式，streaming=out） ----------------

    private static async Task<int> RunSambertAsync(SampleOptions opt)
    {
        var text = opt.Get("text-file") is { } f ? File.ReadAllText(f) : opt.Require("text");
        var output = opt.Get("output", "sambert_out.wav");
        var sambertModel = opt.Get("model", DefaultModel("sambert"));

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

        await using var tts = new SambertSpeechSynthesizer(new SambertSynthesizerOptions
        {
            ApiKey = opt.Get("apikey"),
            Url = opt.Get("url", "wss://dashscope.aliyuncs.com/api-ws/v1/inference"),
            Model = sambertModel,
            // Sambert 没有 voice 参数——发音人就是模型名本身，换音色 = 换 --model
            Format = opt.Get("format", "wav"),
            SampleRate = (int)opt.GetInt("sample-rate", 16000),
            Volume = opt.GetInt("volume", -1) is var vol && vol >= 0 ? (int)vol : null,
            Rate = opt.GetDouble("rate", -1) is var rate && rate > 0 ? rate : null,
            Pitch = opt.GetDouble("pitch", -1) is var pitch && pitch > 0 ? pitch : null,
            WordTimestampEnabled = opt.GetTri("word-timestamp"),
            PhonemeTimestampEnabled = opt.GetTri("phoneme-timestamp"),
            StopTimeout = TimeSpan.FromSeconds(opt.GetInt("stop-timeout", 120)),
        });

        tts.SentenceTimestamps += (_, e) =>
        {
            // 把 words/phonemes 数出来打印，供回归断言「字级/音素级时间戳是否真下发」
            var words = e.Words as JsonArray;
            int phonemes = 0;
            if (words is not null)
                foreach (var w in words)
                    phonemes += (w?["phonemes"] as JsonArray)?.Count ?? 0;
            Console.WriteLine($"[时间戳 {e.BeginTimeMs}-{e.EndTimeMs}ms] {words?.Count ?? 0} 字/{phonemes} 音素" +
                (e.BilledCharacters is { } c ? $"（计费 {c} 字符）" : ""));
        };

        long total = 0;
        await using (var file = File.Create(output))
        {
            await foreach (var chunk in tts.StreamAudioAsync(text, cts.Token))
            {
                await file.WriteAsync(chunk, cts.Token);
                total += chunk.Length;
            }
        }

        if (opt.Get("format", "wav") == "wav" && total >= 44)
        {
            // 回读 wav 头：声明的采样率是否真落到文件里，客户拿它验证服务端升降采样
            var head = new byte[44];
            using var rf = File.OpenRead(output);
            _ = rf.Read(head);
            Console.WriteLine($"WAV 文件头：{System.BitConverter.ToInt32(head, 24)} Hz /" +
                $" {System.BitConverter.ToUInt16(head, 22)} 声道");
        }

        Console.WriteLine($"合成完毕：{text.Length} 字文本 → {output}（{total} 字节），model={sambertModel}。");
        if (tts.Usage is { } sbUsage) Console.WriteLine($"计费：{sbUsage}");
        Console.WriteLine("提示：Sambert 的文本在 run-task 里一次性全量上行，一段文本一个任务；" +
            "仅支持华北2（北京）地域。");
        return 0;
    }

    /// <summary>
    /// 未显式给 --voice 时的配套音色。真机实测：音色与模型必须同线，跨线一律失败——
    /// qwen-audio-3.1-tts-* 只认带 _v3.1 的音色（否则 Engine error [411]），
    /// qwen-audio-3.0-tts-* 反之；cosyvoice 跨线报 [418]。
    /// </summary>
    /// <summary>
    /// 不显式给 <c>--voice</c> 时按模型补的默认音色，**逐型号真机验证**（2026-11-12）。
    /// 关键是别按前缀猜：同一代里 flash 与 plus 的音色表不互通 ——
    /// <c>qwen-audio-3.0-tts-flash</c> 认 <c>longanfengyue</c> 而 <c>longanlingxin</c> 报 InvalidParameter；
    /// <c>qwen-audio-3.0-tts-plus</c> 正好反过来；<c>cosyvoice-v3-flash</c> 两个都行而
    /// <c>cosyvoice-v3-plus</c> 只认 <c>longanyang</c>。按前缀猜错过一次，交付 demo 就会交回
    /// 0 字节音频（这两个 plus 就是这么挂的），所以下面这张表按具体型号写。
    /// </summary>
    private static readonly (string Model, string Voice)[] VerifiedTtsVoices =
    [
        ("qwen-audio-3.1-tts-flash", "longanfengyue_v3.1"),
        ("qwen-audio-3.1-tts-plus", "longanlingxin_v3.1"),
        ("qwen-audio-3.1-tts-next", "longanfengyue_v3.1"),   // Audiogen 面，实测可出声
        ("qwen-audio-3.0-tts-flash", "longanfengyue"),
        ("qwen-audio-3.0-tts-plus", "longanlingxin"),
        ("cosyvoice-v3-flash", "longanhuan_v3"),
        ("cosyvoice-v3-plus", "longanyang"),
        ("cosyvoice-v2", "longxiaochun_v2"),
    ];

    private static string DefaultVoiceFor(string model)
    {
        var hit = Array.Find(VerifiedTtsVoices, v => string.Equals(v.Model, model, StringComparison.Ordinal));
        if (hit.Model is not null) return hit.Voice;

        // 没在表里的名字：仍按线的规律给一个（3.1 带 _v3.1、cosyvoice 带 _v2/_v3），
        // 但这只是兜底，不等于验证过 —— 客户用新名字时该由服务端判，demo 不拦。
        if (model.StartsWith("cosyvoice-v3", StringComparison.Ordinal)) return "longanhuan_v3";
        if (model.StartsWith("cosyvoice", StringComparison.Ordinal)) return "longxiaochun_v2";
        if (ModelRouting.IsQwenAudioTtsModel(model))
            return model.StartsWith("qwen-audio-3.1", StringComparison.Ordinal)
                ? "longanfengyue_v3.1"
                : "longanfengyue";
        return "longxiaochun_v2";
    }

    /// <summary>
    /// 实时翻译的缺省音色。<c>qwen3.8-livetranslate-flash-realtime</c> 必须给：它的服务端
    /// 默认音色 Chelsie 已不被支持，不给就直接失败。给的这个名字是实测通过的一个
    /// （Serena / Ethan / Dylan / Ryan / longanqian 都可以）。
    /// </summary>
    private static string? DefaultTranslateVoiceFor(string model)
        => model.StartsWith("qwen3.8", StringComparison.Ordinal) ? "Serena" : null;

    /// <summary>
    /// Realtime 对话的缺省音色。真机实测：qwen-audio-3.1-realtime-* 不下发 voice 时，
    /// session.created 会带一个不在该模型音色表里的默认值（如 Chelsie），文本路径正常、
    /// 一到音频就 invalid_value，所以示例给 3.1 线补一个确定可用的音色；
    /// qwen-audio-3.0 线与 qwen3.5-omni 线服务端默认音色可用，保持不下发（null）。
    /// 但 qwen3.8-omni 反过来：它的服务端默认音色 Chelsie 已不被支持，不给 voice 直接
    /// 240080 一句应答都拿不到（2026-11-12 真机），所以这一代也必须补 —— 补的是实测
    /// 通过的 Tina（Serena / Dylan 同样可以，Ethan 与合成线的 longanfengyue_v3.1 都不行）。
    /// </summary>
    private static string? DefaultRealtimeVoiceFor(string model)
    {
        if (model.StartsWith("qwen-audio-3.1", StringComparison.Ordinal)) return "longanfengyue_v3.1";
        if (model.StartsWith("qwen3.8-omni", StringComparison.Ordinal)) return "Tina";
        return null;
    }

    // ---------------- filetrans: Fun-ASR 录音文件转写（异步 HTTPS） ----------------

    private static async Task<int> RunFileTransAsync(SampleOptions opt)
    {
        var url = opt.Require("file-url");
        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

        using var client = new FunAsrFileTranscriber(new FileTranscriberOptions
        {
            ApiKey = opt.Get("apikey"),
            PollInterval = TimeSpan.FromMilliseconds(opt.GetInt("poll-ms", 500)),
            CompletionTimeout = TimeSpan.FromSeconds(opt.GetInt("timeout", 600)),
        });

        var progress = new Progress<FileTranscriptionResult>(r =>
            Console.WriteLine($"[{r.TaskStatus}] TaskId={r.TaskId}"));

        var outputs = await client.TranscribeAsync(new FileTranscriptionRequest
        {
            Model = opt.Get("model", DefaultModel("filetrans")),
            FileUrls = new List<string> { url },
            LanguageHints = opt.Get("language-hints") is { } lh ? lh.Split(',').ToList() : null,
            DiarizationEnabled = opt.Has("diarization") ? true : null,
        }, progress, cts.Token);

        foreach (var (subtask, transcription) in outputs)
        {
            Console.WriteLine($"\n== {subtask.FileUrl} ==");
            foreach (var channel in transcription.Transcripts)
            {
                Console.WriteLine($"-- 音轨 {channel.ChannelId}" +
                    $"（语音时长 {channel.ContentDurationMs}ms / 原始 {transcription.Properties?.OriginalDurationMs}ms）");
                foreach (var sentence in channel.Sentences)
                {
                    var speaker = sentence.SpeakerId is { } sp ? $"[SPK{sp}] " : "";
                    Console.WriteLine($"  {speaker}[{sentence.BeginTimeMs}-{sentence.EndTimeMs}ms] {sentence.Text}");
                }
            }
        }
        return 0;
    }

    // ---------------- flash: Fun-ASR Flash 极速文件转写（单次同步 HTTPS） ----------------

    private static async Task<int> RunFlashAsync(SampleOptions opt)
    {
        var audio = RequireFile(opt, "audio"); // 公网 URL / data URI / 本地文件路径
        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

        using var client = new FunAsrFlashFileTranscriber(new FlashFileTranscriberOptions
        {
            ApiKey = opt.Get("apikey"),
        });

        var request = new FlashTranscriptionRequest
        {
            Model = opt.Get("model", DefaultModel("flash")),
            Audio = audio,
            Format = opt.Get("format", GuessFormat(audio)),
            // 裸 pcm/wav 必须带采样率，服务端否则报 DECODE_ERROR: pcm must set sample_rate
            SampleRate = opt.GetInt("sample-rate", -1) is var sr && sr > 0
                ? (int)sr
                : opt.Get("format", GuessFormat(audio)) is "pcm" or "wav" ? 16000 : null,
        };

        if (opt.Has("stream"))
        {
            await foreach (var result in client.TranscribeStreamingAsync(request, cts.Token))
            {
                Console.WriteLine($"[{(result.Sentence.SentenceEnd ? "定稿" : "中间")}] {result.Text}");
            }
        }
        else
        {
            var result = await client.TranscribeAsync(request, cts.Token);
            Console.WriteLine($"request_id={result.RequestId} 用量={result.UsageDurationSeconds}s");
            Console.WriteLine(result.Sentence.Text);
            foreach (var word in result.Sentence.Words)
            {
                Console.WriteLine($"  {word.Text}{word.Punctuation} [{word.BeginTimeMs}-{word.EndTimeMs}ms] fixed={word.Fixed}");
            }
        }
        return 0;
    }

    private static string GuessFormat(string audio)
    {
        foreach (var fmt in new[] { "wav", "mp3", "opus", "aac", "pcm" })
        {
            if (audio.ToLowerInvariant().Contains("." + fmt)) return fmt;
        }
        return "wav";
    }

    // ---------------- chat: Qwen 音频实时对话（Realtime WebSocket） ----------------

    private static async Task<int> RunChatAsync(SampleOptions opt)
    {
        var audioPath = opt.Get("audio");
        if (audioPath is not null && IsLocalAudioPath(audioPath) && !File.Exists(audioPath))
            throw new ArgumentException($"--audio 指向的文件不存在或不可读：{audioPath}");
        var output = opt.Get("output", "response_24k.pcm");

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

        var model = opt.Get("model", DefaultModel("chat"));
        await using var chat = new QwenRealtimeConversation(new QwenRealtimeConversationOptions
        {
            ApiKey = opt.Get("apikey"),
            Model = model,
            Voice = opt.Get("voice") ?? DefaultRealtimeVoiceFor(model),
            Instructions = opt.Get("instructions"),
            Modalities = [.. opt.Get("modalities", "text,audio").Split(',', StringSplitOptions.RemoveEmptyEntries)],
            EnableSpeechEmotion = opt.Has("no-speech-emotion") ? false : (bool?)null,
            MaxHistoryTurns = opt.GetInt("max-history-turns", -1) is var v && v > 0 ? (int)v : null,
            ToolsJson = opt.Get("tools"),
            // --push-to-talk 优先：不轮次检测（手动 commit + response.create）
            TurnDetectionMode = opt.Has("push-to-talk") ? QwenTurnDetectionMode.PushToTalk
                : opt.Get("turn-detection") == "smart_turn" ? QwenTurnDetectionMode.SmartTurn
                : QwenTurnDetectionMode.ServerVad,
            VadThreshold = opt.GetDouble("vad-threshold", double.NaN) is var vt && !double.IsNaN(vt) ? vt : null,
            VadSilenceMs = opt.GetInt("vad-silence", -1) is var vs && vs > 0 ? (int)vs : null,
            FinishMode = ParseFinishMode(opt),
        });

        Console.WriteLine($"模型 {model} → 收尾方式 {chat.FinishMode}" +
            (ModelRouting.IsKnownRealtimeModel(model)
                ? ""
                : "（未在册模型，按保守策略；若收尾异常可用 --finish-mode 覆盖）"));

        chat.SessionReady += (_, id) => Console.WriteLine($"会话就绪 SessionId={id}");
        chat.UserSpeechStarted += (_, _) => Console.WriteLine("\n[用户开始说话]");
        chat.UserSpeechStopped += (_, _) => Console.WriteLine("[用户说完]");
        chat.UserTranscriptUpdated += (_, e) => Console.Write($"\r[我] {e.Text}          ");
        chat.UserTranscriptCompleted += (_, e) => Console.WriteLine($"\n[我·定稿] {e.Text}");
        chat.AssistantTextDelta += (_, e) => Console.Write(e.Delta);
        chat.AssistantTextCompleted += (_, e) => Console.WriteLine($"\n[助手·定稿] {e.Text}");
        var turn = new TurnTracker();
        // response.created 只从原始事件里取：它是「服务端开始出这一轮」的唯一信号，
        // 光看 ResponseCompleted 分不清「还没开始」和「已经说完」
        chat.RawServerEvent += (_, e) => { if (e.Type == "response.created") turn.OnStarted(); };
        chat.ResponseCompleted += (_, s) =>
        {
            turn.OnCompleted();
            Console.WriteLine($"[本轮结束 status={s.Status} tokens={s.TotalTokens}" +
                $"（音频入 {s.AudioInputTokens} / 出 {s.AudioOutputTokens}）" +
                (s.FailureReason is null ? "" : $" 原因: {s.FailureReason}"));
        };
        chat.FunctionCallReceived += async (_, e) =>
        {
            Console.WriteLine($"[工具调用] {e.Name}({e.ArgumentsJson})");
            // 示例回一个固定结果；实际业务在此执行本地逻辑
            try { await chat.SendFunctionCallOutputAsync(e.CallId, "{\"result\":\"ok\"}", cts.Token); }
            catch (Exception ex) { Console.Error.WriteLine(ex.Message); }
        };
        chat.ErrorOccurred += (_, e) => { Console.Error.WriteLine($"\n[错误] {e}"); turn.OnFaulted(); };

        await using var outAudio = File.Create(output);
        chat.AssistantAudioChunk += (_, e) => outAudio.Write(e.Pcm); // 24k 单声道 16bit PCM

        await chat.ConnectAsync(cts.Token);

        if (audioPath is not null)
        {
            Console.WriteLine($"推送 {audioPath} ...");
            await PushPcmAsync((m, t) => chat.AppendAudioAsync(m, t), audioPath, cts.Token);
        }
        else
        {
            Console.WriteLine("未指定 --audio，10 秒空推演示（Ctrl+C 退出）...");
            await PushSilenceAsync((m, t) => chat.AppendAudioAsync(m, t), 500, cts.Token);
        }

        // push-to-talk 下服务端不做轮次检测，不 commit + response.create 就永远不会有这一轮
        if (opt.Has("push-to-talk"))
        {
            await chat.CommitAudioAsync(cts.Token);
            await chat.CreateResponseAsync(null, cts.Token);
        }

        var waited = await WaitForTurnsAsync(turn, opt, cts.Token);
        await chat.FinishAsync(cts.Token);
        var downBytes = new FileInfo(output).Length;
        if (waited == TurnWait.TimedOut)
        {
            Console.Error.WriteLine($"注意：本轮应答没在等待窗口内结束（--wait-response，默认 {DefaultWaitResponseSeconds}s），" +
                $"已收音频 {downBytes} 字节。要么继续加大窗口，要么这就是服务端提前截断——重试一次。");
        }
        else if (waited == TurnWait.NeverStarted)
        {
            Console.Error.WriteLine("注意：服务端没有开始这一轮（多半尾静音不够、VAD 没判出说话结束）。" +
                "试试 --vad-silence 800 或在音频末尾多留 1s 静音。");
        }
        Console.WriteLine($"对话结束，应答音频已写入 {output}（{downBytes} 字节）。");
        return 0;
    }

    // ---------------- live: Qwen-Audio-Live 全双工语音会话（第三套事件方言） ----------------

    /// <summary>
    /// live 不给 <c>--voice</c> 时按前台模型线补的配套音色。真机实测音色跟前台模型走：
    /// 4.0 前端用 live 音色（默认 yunshu），3.1 前端用 _v3.1 合成音色（跨线报 Unsupported voice）。
    /// </summary>
    private static string DefaultLiveVoiceFor(string front)
        => front.StartsWith("qwen-audio-4.0", StringComparison.Ordinal) ? "yunshu" : "longanfengyue_v3.1";

    private static QwenLiveDelegationMode ParseLiveDelegation(string? value)
        => value switch
        {
            null or "" or "client" => QwenLiveDelegationMode.Client,
            "responses" => QwenLiveDelegationMode.Responses,
            "none" => QwenLiveDelegationMode.None,   // 实测：会话能建、输入能转写，但模型永不开口
            var other => throw new ArgumentException($"--delegation 取值非法: {other}（client|responses|none）"),
        };

    private static async Task<int> RunLiveAsync(SampleOptions opt)
    {
        var audioPath = opt.Get("audio");
        if (audioPath is not null && IsLocalAudioPath(audioPath) && !File.Exists(audioPath))
            throw new ArgumentException($"--audio 指向的文件不存在或不可读：{audioPath}");
        var text = opt.Get("text");
        var output = opt.Get("output", "live_response_24k.pcm");
        var model = opt.Get("model", DefaultModel("live"));
        var front = opt.Get("front", "qwen-audio-4.0-realtime-preview");
        var waitSeconds = opt.GetInt("wait-response", 40);
        // 轮次模式与音色都由 --front 决定（实测：4.0→duplex+live 音色、3.1→server_vad+_v3.1 音色），
        // 用户不用自己配对；--voice 显式给出时以客户为准。
        var turnMode = front.StartsWith("qwen-audio-4.0", StringComparison.Ordinal)
            ? QwenLiveTurnMode.Duplex
            : QwenLiveTurnMode.ServerVad;
        var voice = opt.Get("voice") ?? DefaultLiveVoiceFor(front);
        var delegation = ParseLiveDelegation(opt.Get("delegation"));

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

        await using var live = new QwenLiveConversation(new QwenLiveConversationOptions
        {
            ApiKey = opt.Get("apikey"),
            Model = model,
            FrontModel = front,
            Voice = voice,
            TurnDetectionMode = turnMode,
            Delegation = delegation,
            ResponsesModel = opt.Get("responses-model"),
            Instructions = opt.Get("instructions"),
            // 收尾等 session.closed 回执；实测服务端发完该帧不关 TCP，SDK 收到即主动断连，15s 足够
            StopTimeout = TimeSpan.FromSeconds(opt.GetInt("stop-timeout", 15)),
        });

        Console.WriteLine($"入口 {model} / 前台 {front} / 轮次 {turnMode} / 音色 {voice} / 委派 {delegation}");

        live.SessionReady += (_, id) => Console.WriteLine($"会话就绪 SessionId={id}");
        live.UserTranscriptDelta += (_, e) => Console.Write($"\r[我] {e.Text}          ");
        var answer = string.Empty;
        live.AssistantTextDelta += (_, e) =>
        {
            answer += e.Text;
            Console.Write($"\r[答] {answer}          ");
        };
        live.DelegationCreated += (_, s) => Console.WriteLine($"\n[任务派发 {s.DelegationId}] {s.Summary}");
        live.BackendEvent += (_, e) =>
        {
            // responses 委派：后台 token 账单随内层 response.completed 返回
            if (e.Type?.Contains("completed", StringComparison.Ordinal) == true)
            {
                var usage = ((e.Root["event"] as System.Text.Json.Nodes.JsonObject)?["response"])?["usage"];
                Console.WriteLine($"\n[后台事件 {e.Type}] usage={usage?.ToJsonString() ?? "-"}");
            }
        };
        live.FunctionCall += (_, e) => Console.WriteLine($"\n[前台函数 {e.Name} call={e.CallId}] {e.ArgumentsJson}");
        live.ErrorOccurred += (_, e) => Console.Error.WriteLine($"\n[错误] {e.ServerErrorMessage ?? e.ToString()}");

        long total = 0;
        await live.ConnectAsync(cts.Token);
        await using (var outAudio = File.Create(output))
        {
            EventHandler<QwenLiveAudioChunkEventArgs> writeChunk = (_, e) =>
            {
                outAudio.Write(e.Pcm);
                total += e.Pcm.Length;
            };
            live.AssistantAudioChunk += writeChunk;

            if (audioPath is not null && File.Exists(audioPath))
            {
                // 16k 单声道 16bit：40ms = 1280 字节。duplex 会话必须持续喂帧维持时间线，
                // 断了喂帧服务端就认为静音。
                var pcm = await File.ReadAllBytesAsync(audioPath, cts.Token);
                for (int off = 0; off < pcm.Length; off += 1280)
                {
                    await live.AppendAudioAsync(pcm.AsMemory(off, Math.Min(1280, pcm.Length - off)), cts.Token);
                    await Task.Delay(40, cts.Token);
                }
                // 尾部补 ~1s 静音帮助判尾
                var silence = new byte[1280];
                for (int i = 0; i < 25; i++)
                {
                    await live.AppendAudioAsync(silence, cts.Token);
                    await Task.Delay(40, cts.Token);
                }
            }
            else if (!string.IsNullOrEmpty(text))
            {
                await live.SendUserTextAsync(text, cts.Token);
                Console.WriteLine("[提示] 实测文本项不触发前台语音回复，要听回答请 --audio 上行问句。");
            }

            // duplex 的回复是流式的：字幕连续 3s 不再增长视为本轮说完，提前 close 会掐断本轮。
            var t0 = DateTime.UtcNow;
            var prev = string.Empty;
            var lastGrowth = t0;
            while ((DateTime.UtcNow - t0).TotalSeconds < waitSeconds)
            {
                await DelayQuiet(100, cts.Token);
                if (cts.IsCancellationRequested) break;
                if (answer != prev)
                {
                    prev = answer;
                    lastGrowth = DateTime.UtcNow;
                }
                else if (answer.Length >= 4 && (DateTime.UtcNow - lastGrowth).TotalSeconds > 3.0)
                {
                    break;
                }
                else if (answer.Length == 0 && (DateTime.UtcNow - t0).TotalSeconds > 25)
                {
                    break;   // 25s 没有任何字幕：多半是上行没判出轮次，别干等
                }
            }
            live.AssistantAudioChunk -= writeChunk; // 文件已关：收尾阶段迟到的音频分片不再落盘
        }

        await live.FinishAsync();
        var u = live.Usage;
        Console.WriteLine($"\n会话结束：计费 {(u?.Seconds is { } s ? s.ToString("0.##") : "?")}s" +
            $"（按秒，最少 3s），应答音频 {total} 字节 → {output}。");
        return 0;
    }

    // ---------------- translate: Qwen 实时翻译（Realtime WebSocket） ----------------

    private static async Task<int> RunTranslateAsync(SampleOptions opt)
    {
        var audioPath = RequireFile(opt, "audio");
        var output = opt.Get("output", "translated.pcm");

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

        var trModel = opt.Get("model", DefaultModel("translate"));
        await using var tr = new QwenLiveTranslator(new QwenLiveTranslateOptions
        {
            ApiKey = opt.Get("apikey"),
            Model = trModel,
            SourceLanguage = opt.Get("source", "zh"),
            TargetLanguage = opt.Get("target", "en"),
            TranscriptionModel = opt.Get("asr-model", "qwen3-asr-flash-realtime"),
            EnableVoiceClone = opt.Has("voice-clone") ? true : null,
            // qwen3.8-livetranslate 的服务端默认音色 Chelsie 不在它自己的支持表里
            // （实测直接 240080「Voice 'Chelsie' is not supported」，一句译文都拿不到），
            // 所以这一代必须显式给音色；3.5 保持不下发、由服务端决定。
            Voice = opt.Get("voice") ?? DefaultTranslateVoiceFor(trModel),
            FinishMode = ParseFinishMode(opt),
        });

        Console.WriteLine($"模型 {trModel} → 收尾方式 {tr.FinishMode}");

        tr.SessionReady += (_, id) => Console.WriteLine($"会话就绪 SessionId={id}");
        tr.SourceTranscriptUpdated += (_, e) => Console.Write($"\r[原文] {e.Text}          ");
        tr.SourceTranscriptCompleted += (_, e) => Console.WriteLine($"\n[原文·定稿] {e.Text}");
        tr.TranslationTextDelta += (_, e) => Console.Write(e.Delta);
        tr.TranslationCompleted += (_, e) => Console.WriteLine($"\n[译文·定稿] {e.Text}");
        var turn = new TurnTracker();
        tr.RawServerEvent += (_, e) => { if (e.Type == "response.created") turn.OnStarted(); };
        tr.ResponseCompleted += (_, s) =>
        {
            turn.OnCompleted();
            Console.WriteLine($"[本轮结束 status={s.Status} tokens={s.TotalTokens}" +
                (s.FailureReason is null ? "" : $" 原因: {s.FailureReason}"));
        };
        tr.ErrorOccurred += (_, e) => { Console.Error.WriteLine($"\n[错误] {e}"); turn.OnFaulted(); };

        await tr.ConnectAsync(cts.Token);

        await using var outAudio = File.Create(output);
        tr.TranslatedAudioChunk += (_, e) => outAudio.Write(e.Pcm);

        await PushPcmAsync((m, t) => tr.AppendAudioAsync(m, t), audioPath, cts.Token);

        // 最后一段的译文语音常常还没吐完就 finish，产物会被截掉一小截：先等再收
        var waited = await WaitForTurnsAsync(turn, opt, cts.Token);
        await tr.FinishAsync(cts.Token);
        var downBytes = new FileInfo(output).Length;
        if (waited == TurnWait.TimedOut)
            Console.Error.WriteLine($"注意：最后一段译文没在等待窗口内结束（--wait-response，默认 {DefaultWaitResponseSeconds}s），" +
                $"已收语音 {downBytes} 字节。");
        else if (waited == TurnWait.NeverStarted)
            Console.Error.WriteLine($"注意：没有触发任何一轮应答（尾静音可能不够），已收语音 {downBytes} 字节。");
        Console.WriteLine($"翻译结束，译文语音已写入 {output}（{downBytes} 字节）。");
        return 0;
    }

    // ---------------- 帮助 ----------------

    /// <summary>
    /// 校验输入文件是否存在。不存在就报用法错误（一行提示 + 退出码 1）：
    /// 拼错路径是最常见的操作，不该在会话都建好之后才失败，更不该让
    /// <see cref="FileNotFoundException"/> 穿过 Main 的 catch 变成一屏堆栈。
    /// </summary>
    private static string RequireFile(SampleOptions opt, string key)
    {
        var path = opt.Require(key);
        if (IsLocalAudioPath(path) && !File.Exists(path))
        {
            throw new ArgumentException($"--{key} 指向的文件不存在或不可读：{path}");
        }
        return path;
    }

    /// <summary>--audio 既可以是本地文件，也可以是 URL 或 data: URI，只有前者需要查存在性。</summary>
    private static bool IsLocalAudioPath(string value)
        => !(value.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
             || value.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
             || value.StartsWith("data:", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// 按 20ms/帧推送 16k 单声道 16bit PCM，末尾补 1s 静音帮服务端 VAD 判尾。
    /// 服务端中途断连时停止推流并返回（已收到的识别/应答结果仍然可用）。
    /// </summary>
    private static Task PushPcmAsync(
        Func<Memory<byte>, CancellationToken, Task> send, string path, CancellationToken ct)
        => PushFramesAsync(async (push) =>
        {
            Stream handle;
            try
            {
                handle = File.OpenRead(path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new ArgumentException($"--audio 指向的文件不存在或不可读：{path}（{ex.Message}）");
            }
            await using var pcm = handle;
            var buffer = new byte[640];
            int read;
            while ((read = await pcm.ReadAsync(buffer, ct)) > 0)
            {
                await push(buffer.AsMemory(0, read));
            }
        }, tailSilenceFrames: 50, send, ct);

    private static Task PushSilenceAsync(
        Func<Memory<byte>, CancellationToken, Task> send, int frames, CancellationToken ct)
        => PushFramesAsync(async push =>
        {
            var one = new byte[640];
            for (int i = 0; i < frames; i++) await push(one);
        }, tailSilenceFrames: 0, send, ct);

    private static async Task PushFramesAsync(
        Func<Func<Memory<byte>, Task>, Task> source, int tailSilenceFrames,
        Func<Memory<byte>, CancellationToken, Task> send, CancellationToken ct)
    {
        var silence = new byte[640];
        async Task Push(Memory<byte> frame)
        {
            try
            {
                await send(frame, ct);
            }
            catch (DashScopeException ex) when (ex.Code is DashScopeErrorCode.SocketClosed
                                                or DashScopeErrorCode.NetworkError)
            {
                Console.Error.WriteLine($"连接中断，停止推流：{ex.Message}");
                throw new PushAbortedException();
            }
            await Task.Delay(20, ct);
        }

        try
        {
            await source(Push);
            for (int i = 0; i < tailSilenceFrames; i++) await Push(silence); // 补尾部静音
        }
        catch (PushAbortedException)
        {
            // 已通知用户，收尾照常进行
        }
    }

    /// <summary>推流因连接中断而提前结束的内部信号。</summary>
    private sealed class PushAbortedException : Exception;

    private const int DefaultWaitResponseSeconds = 60;

    private enum TurnWait { Completed, NeverStarted, TimedOut, Skipped }

    /// <summary>
    /// 这一轮应答的状态：response.created 记开始、response.done 记结束、error 记失败。
    /// 只看 response.done 分不出「服务端还没开始出这一轮」和「这一轮已经说完」，
    /// 收尾前必须靠这两个计数才能判断该不该断开。
    /// </summary>
    private sealed class TurnTracker
    {
        int _started, _finished;
        public bool Faulted { get; private set; }
        public void OnStarted() => Interlocked.Increment(ref _started);
        public void OnCompleted() => Interlocked.Increment(ref _finished);
        public void OnFaulted() => Faulted = true;
        public bool AllDone => Volatile.Read(ref _finished) >= Volatile.Read(ref _started)
                               && Volatile.Read(ref _started) > 0;
        public bool Started => Volatile.Read(ref _started) > 0;
    }

    /// <summary>
    /// 收尾前等本轮应答出完。<c>qwen-audio-*-realtime</c> 的收尾是发 <c>session.finish</c>
    /// 后直接断开（服务端不回 <c>session.finished</c>），此时若服务端还在合成应答语音，
    /// 没下发的音频帧会被整段丢弃：真机对照实测「推完立刻 finish」下行 0 字节、连应答文本
    /// 都没有；等 response.done 再收尾，同一份素材能拿到 30 万~90 万字节。所以示例先等再收，
    /// 否则客户照抄过去，只会得出「SDK 丢音频」这个错误结论。
    /// </summary>
    private static async Task<TurnWait> WaitForTurnsAsync(
        TurnTracker turn, SampleOptions opt, CancellationToken ct)
    {
        var seconds = (int)opt.GetInt("wait-response", DefaultWaitResponseSeconds);
        if (seconds <= 0) return TurnWait.Skipped;   // 明确不等：收尾时机由调用方自己负责

        // 一句长语音服务端可能连开几轮：AllDone 之后再静默一会儿复查，确认没新轮才断开
        const int SettleMs = 400;
        const int NoTurnGraceMs = 10_000;   // 这么久没有 response.created：尾点没判出来，别干等
        var pushedAt = DateTime.UtcNow;
        while (DateTime.UtcNow - pushedAt < TimeSpan.FromSeconds(seconds))
        {
            if (ct.IsCancellationRequested || turn.Faulted) return TurnWait.Completed;
            if (turn.AllDone)
            {
                await DelayQuiet(SettleMs, ct);
                if (!turn.AllDone || turn.Faulted) continue;   // 静默期内又开了新轮，继续等
                return TurnWait.Completed;
            }
            if (!turn.Started && (DateTime.UtcNow - pushedAt).TotalMilliseconds > NoTurnGraceMs)
                return TurnWait.NeverStarted;
            await DelayQuiet(100, ct);
        }
        return TurnWait.TimedOut;
    }

    /// <summary>等待窗口里 Ctrl+C 造成的取消不是异常路径，吞掉即可。</summary>
    private static async Task DelayQuiet(int ms, CancellationToken ct)
    {
        try { await Task.Delay(ms, ct); }
        catch (OperationCanceledException) { }
    }

    /// <summary>--finish-mode wait|no-wait|close；不给则留给 SDK 按模型名判定。</summary>
    private static QwenRealtimeFinishMode? ParseFinishMode(SampleOptions opt)
        => opt.Get("finish-mode") switch
        {
            "wait" => QwenRealtimeFinishMode.FinishAndWait,
            "no-wait" => QwenRealtimeFinishMode.FinishWithoutWait,
            "close" => QwenRealtimeFinishMode.CloseOnly,
            null or "" => null,
            var other => throw new ArgumentException($"--finish-mode 取值非法: {other}（wait|no-wait|close）"),
        };

    /// <summary>
    /// 交付 demo 的模型清单：<strong>每一条都在真机上跑通过</strong>（最后一次全量核对
    /// 2026-11-12，逐个模型一段真音频，判定标准是「拿到非空结果」，不是「接口没报错」）。
    /// 每个面的第一项即该命令 <c>--model</c> 的默认值，qwen-audio-3.1 一律排在最前。
    /// 默认值、help 里的候选列表、<c>models</c> 子命令都由这张表生成：
    /// 之前它们分散在六处硬写，出现过 help 与真机不一致（fun-asr-realtime 的日期尾巴）。
    /// 已知不可用的名字也留在这里（可用=false），免得客户按别处的列表去试。
    /// </summary>
    private static readonly (string Face, string Model, bool Works, string Note)[] VerifiedModels =
    [
        // —— 实时语音识别（WS task 双工协议）——
        ("asr", "qwen-audio-3.1-asr-flash-streaming", true, "默认。持续下发中间结果"),
        ("asr", "qwen-audio-3.1-asr-flash-message", true, "默认只出定稿；--intermediate 1 才有中间结果"),
        ("asr", "qwen-audio-3.0-asr-flash-streaming", true, "上一代，行为同 3.1 streaming"),
        ("asr", "fun-asr-realtime", true, "Fun-ASR 线实时模型，需要时可直接指定"),
        ("asr", "fun-asr-flash-8k-realtime", true,
         "8kHz 电话音频：--sample-rate 8000。声明值必须与真实音频一致——服务端不校验，"
         + "16k 音频声明成 8000 会静默吞字（实测「今天天气不错」→「天气不错」）且不报错"),
        ("asr", "paraformer-realtime-v2", true, "老一代；会把「百炼」写成「百练」"),
        ("asr", "paraformer-realtime-8k-v2", true, "8kHz：--sample-rate 8000"),
        // 快照名确实存在，但只有当前这一批；更早的快照已下线。2026-11-12 平台清单 + 真机双确认
        ("asr", "fun-asr-realtime-2026-02-28", true, "fun-asr-realtime 的快照版（近场 VAD 优化）"),
        ("asr", "fun-asr-flash-8k-realtime-2026-01-28", true, "8kHz 快照版：--sample-rate 8000"),
        ("asr", "qwen-audio-3.0-asr-flash-message", false, "服务端无此名 ModelNotFound；-message 只有 3.1 有"),

        // —— 流式语音合成（WS task 双工协议）——
        ("tts", "qwen-audio-3.1-tts-flash", true, "默认。音色必须带 _v3.1（如 longanfengyue_v3.1）；按 token 计费，回执见 Usage"),
        ("tts", "qwen-audio-3.1-tts-plus", true, "音色同样要 _v3.1（longanlingxin_v3.1）；按 token 计费，回执见 Usage"),
        ("tts", "qwen-audio-3.0-tts-flash", true, "音色不带后缀（longanfengyue）；按 token 计费，回执见 Usage"),
        ("tts", "qwen-audio-3.0-tts-plus", true, "音色 longanlingxin；按 token 计费，回执见 Usage"),
        ("tts", "cosyvoice-v3-flash", true, "音色 longanyang 或 longanhuan_v3"),
        ("tts", "cosyvoice-v3-plus", true, "音色 longanyang"),
        ("tts", "cosyvoice-v2", true, "音色 longxiaochun_v2"),
        // Audiogen：生成脚本走 parameters.text_prompt，不是 input.text。
        // 用本 SDK 的 ExtraParametersJson 就能调（见 tts --text-prompt），但明显慢，StopTimeout 要放大。
        ("tts", "qwen-audio-3.1-tts-next", true,
         "Audiogen（人声/音效/环境音/BGM）：--text-prompt 给脚本，合成慢，StopTimeout 已放大到 180s"),
        ("tts", "cosyvoice-v3.5-flash", false,
         "只接受声音克隆/声音设计得到的音色 id；系统音色一律 Engine error [418]（8 个候选音色实测全拒）"),
        ("tts", "cosyvoice-v3.5-plus", false, "同上：v3.5 面向复刻音色，本 demo 用系统音色调不通"),
        // qwen3-tts 也在平台清单里，但不是这套 run-task 合成协议
        ("tts", "qwen3-tts-flash", false, "服务端 ModelNotFound：它不走这套 task 合成协议"),
        ("tts", "qwen3-tts-flash-realtime", false, "服务端回 Invalid message：报文形态不同（非 task 协议）"),

        // —— Sambert 语音合成（同一条百炼通道，但走 streaming=out 单发协议，见 sambert 命令）——
        // 平台在册 sambert-*-v1 共 43 个，同一形态；下表是逐条真机验证过的代表。
        ("sambert", "sambert-zhichu-v1", true, "默认。48kHz 舌尖男声（--sample-rate 48000 为原生，16000 服务端自动降采样）；按字符计费（回执见 Usage）"),
        ("sambert", "sambert-zhinan-v1", true, "48kHz 广告男声"),
        ("sambert", "sambert-zhijia-v1", true, "48kHz 标准女声"),
        ("sambert", "sambert-zhihao-v1", true, "16kHz 咨询男声"),
        ("sambert", "sambert-zhishu-v1", true, "16kHz 资讯男声"),
        ("sambert", "sambert-zhimiao-emo-v1", true, "16kHz 多情感女声"),
        ("sambert", "sambert-beth-v1", true, "美式英文 咨询女声：待合成文本请用英文"),
        ("sambert", "sambert-brian-v1", true, "美式英文 客服男声：待合成文本请用英文"),
        ("sambert", "sambert-xiaoyun-v1", false, "平台在册清单里没有这个名字：服务端回 Model not exist（NLS 老名册 ≠ 百炼在册）"),

        // —— 录音文件转写（异步两段式 HTTP）——
        ("filetrans", "qwen-audio-3.1-asr-flash-filetrans", true, "默认"),
        ("filetrans", "qwen-audio-3.0-asr-flash-filetrans", true, "上一代"),
        ("filetrans", "fun-asr", true, "支持 --diarization 说话人分离；只能走这一面，拿到 asr 会 ModelNotFound"),
        ("filetrans", "paraformer-v2", true, "老一代，同一套参数"),
        ("filetrans", "paraformer-8k-v2", true, "8kHz 电话录音"),
        // qwen3-asr-* 也在平台清单里，但它要的是另一种报文，不是我们这两个客户端的形态
        ("filetrans", "qwen3-asr-flash-filetrans", false,
         "任务能建、跑阶段失败：A valid file URL is required.（它不读 input.file_urls，报文形态不同）"),

        // —— 录音文件转写（Flash 单次同步 HTTP）——
        ("flash", "qwen-audio-3.1-asr-flash", true, "默认"),
        ("flash", "qwen-audio-3.0-asr-flash", true, "上一代"),
        ("flash", "fun-asr-flash-2026-06-15", true, "带日期后缀的快照，确实存在且可用"),
        ("flash", "qwen3-asr-flash", false,
         "平台在册但不是本客户端的报文形态（服务端要 prompt/messages 形式），命名规则也不匹配，别硬调"),

        // —— 实时语音对话（Qwen Realtime 单连接协议）——
        ("chat", "qwen-audio-3.1-realtime-plus", true, "默认。音色表与合成线不同，见下方注"),
        ("chat", "qwen-audio-3.1-realtime-flash", true, "同 3.1 plus，轻量档"),
        ("chat", "qwen-audio-3.0-realtime-plus", true, "上一代"),
        ("chat", "qwen-audio-3.0-realtime-flash", true, "上一代轻量档"),
        // omni 家族：收尾是 CloseOnly（服务端不认 session.finish），音色表也自成一族
        ("chat", "qwen3.5-omni-plus-realtime", true, "不给音色即可；服务端 VAD 偶发不起本轮（7 次 1 次），重试就好"),
        ("chat", "qwen3.5-omni-plus-realtime-2026-03-15", true, "3.5 plus 的快照"),
        ("chat", "qwen3.5-omni-flash-realtime", true, "轻量档"),
        ("chat", "qwen3.8-omni-flash-realtime", true,
         "必须显式音色（默认 Chelsie 被拒）；实测 Tina/Serena/Dylan 可，Ethan 与合成线音色不可。demo 已自动补 Tina"),
        ("chat", "qwen3-omni-flash-realtime-2025-09-15", true,
         "老快照：会话能建但服务端 VAD 不起本轮（调 --vad-silence/--vad-threshold 也没用），加 --push-to-talk 实测可出应答"),

        // —— 全双工语音会话（Qwen-Audio-Live，第三套事件方言：与 chat 同端点但词汇互不通用）——
        ("live", "qwen-audio-3.1-live", true, "默认。全双工方言：session.update 必带前台模型+delegation；按会话秒计费（最少 3 秒）"),
        ("live", "qwen-audio-4.0-live", false, "URL 无此名：握手即被关，live 入口现仅 3.1"),
        ("live", "qwen-audio-3.0-live", false, "同上，服务端无此名"),
        ("live", "qwen-audio-live", false, "无裸名入口"),

        // —— 实时翻译（Qwen Realtime 单连接协议）——
        ("translate", "qwen3.5-livetranslate-flash-realtime", true, "默认。内部 ASR 用 qwen3-asr-flash-realtime（--asr-model 可换）"),
        ("translate", "qwen3.5-livetranslate-flash-realtime-2026-05-19", true, "3.5 的快照版"),
        // 3.8 能用，但它的服务端默认音色 Chelsie 不在支持表内：不显式给 --voice 就直接 240080
        ("translate", "qwen3.8-livetranslate-flash-realtime", true,
         "可用，但必须显式 --voice（实测 Serena / Ethan / Dylan / Ryan / longanqian 可，默认 Chelsie 被拒）"),
        ("translate", "qwen3-livetranslate-flash-realtime", false, "服务端 2026-10-10 起下线：建会话成功、推流即被关，译文 0 字节"),
        ("translate", "qwen-audio-3.1-livetranslate-flash-realtime", false, "同上，3.1 没有可用的翻译形态"),
    ];

    /// <summary>该面第一个可用模型，即 <c>--model</c> 的默认值。</summary>
    private static string DefaultModel(string face)
        => VerifiedModels.First(m => m.Face == face && m.Works).Model;

    /// <summary>该面全部可用模型，供 help 与 models 子命令生成候选列表。</summary>
    private static string[] UsableModels(string face)
        => VerifiedModels.Where(m => m.Face == face && m.Works).Select(m => m.Model).ToArray();

    /// <summary>
    /// 该面可用模型的换行清单，★ 标出默认值。宽度按 help 的缩进排好，
    /// 这样 help 里的模型列表永远等于这张表，不会再出现文档与真机各说一套。
    /// </summary>
    private static string ModelLines(string face, int indent = 12, int width = 92)
    {
        var def = DefaultModel(face);
        var pad = new string(' ', indent);
        var line = new System.Text.StringBuilder();
        var wrapped = new List<string>();
        foreach (var m in UsableModels(face))
        {
            var item = (m == def ? "★" + m : m) + "、";
            if (line.Length + item.Length > width && line.Length > 0)
            {
                wrapped.Add(line.ToString());
                line.Clear();
            }
            line.Append(item);
        }
        if (line.Length > 0) wrapped.Add(line.ToString());
        return string.Join("\n" + pad, wrapped).TrimEnd('、');
    }

    private static int ShowModels(SampleOptions opt)
    {
        // --names-only：只打印该面可用的模型名，一行一个。门禁与脚本要消费这张表，
        // 而人看的排版输出（★/缩进/备注）不该被当作契约 —— 上一版用 awk 取列就取错过，
        // 把备注里的词当模型名传上去，报「Model not found (音色同样要)」。
        if (opt.Has("names-only"))
        {
            var face = opt.Get("face");
            foreach (var m in VerifiedModels)
            {
                if (m.Works && (face is null || string.Equals(m.Face, face, StringComparison.OrdinalIgnoreCase)))
                    Console.WriteLine(m.Model);
            }
            return 0;
        }

        var filter = opt.Get("face");
        Console.WriteLine("百炼语音模型清单（交付 demo 逐条真机验证；★ = 该命令 --model 默认值）");
        Console.WriteLine();
        foreach (var group in VerifiedModels.GroupBy(m => m.Face))
        {
            if (filter is not null
                && !string.Equals(group.Key, filter, StringComparison.OrdinalIgnoreCase)) continue;
            Console.WriteLine($"  {group.Key}  （dashscope {group.Key}）");
            foreach (var m in group)
            {
                var mark = m.Works ? (m.Model == DefaultModel(group.Key) ? "★" : " ") : "✗";
                Console.WriteLine($"    {mark} {m.Model,-40} {m.Note}");
            }
            Console.WriteLine();
        }
        Console.WriteLine("  只看某一面：dashscope models --face asr");
        Console.WriteLine("  不可用的名字（✗）列在这里是为了别去试；换名请用同面 ★ 那一条。");
        return 0;
    }

    /// <summary>每个命令的选项说明。<c>dashscope &lt;command&gt; --help</c> 只显示对应条目。</summary>
    private static readonly (string Name, string Help)[] CommandHelps =
    [
        ("asr", $"""
            asr         实时语音识别(WebSocket)
                        --audio <文件> [--model <下表之一>]
                        [--sample-rate 16000] [--format pcm]
                        [--max-sentence-silence 800] [--intermediate 1|0] [--url wss://...]
                        可用模型(★ 为默认，全部真机验证)：
                        {ModelLines("asr")}
                        注一：3.1 这一面有两个名字，差别只在结果形态 —— streaming 持续下发
                        中间结果；-message 默认只出定稿，要中间结果得 --intermediate 1。
                        它们与 fun-asr-realtime / paraformer-realtime-* 共用同一条 task 协议
                        与同一套参数。3.1 的 asr-flash 与 asr-flash-filetrans 是文件转写，
                        不在这条命令上。
                        注二：这张表只收本 demo 实测跑通的名字，已下线的（旧快照、
                        fun-asr-mtl 等）不列。平台当前在册哪些，拉 GET /api/v1/models 对表。
                        注三：8kHz 电话音频选名字里带 8k 的并给 --sample-rate 8000。
                        声明值必须与真实音频一致：服务端不校验采样率，16k 音频声明成 8000
                        不报错，但会静默吞字、降质（真机实测）。
            """),
        ("tts", $"""
            tts         流式语音合成(WebSocket)
                        --text "句1|句2" | --text-file <文件> --output <文件>
                        [--model <下表之一>] [--voice <音色>]
                        [--sample-rate 22050] [--format pcm|wav|mp3|opus] [--volume 50] [--rate 1.0]
                        可用模型(★ 为默认，全部真机验证)：
                        {ModelLines("tts")}
                        注：不给 --voice 时按 --model 自动补配套音色(3.1 带 _v3.1，
                        3.0 不带，cosyvoice 各自一张表)。音色与模型必须同线，跨线服务端报
                        Engine error [411](qwen-audio)或 [418](cosyvoice)。
                        注：Sambert(sambert-*-v1)不在这张表里 —— 它虽走同一条百炼通道，
                        但只认文本一次性上行的单发协议，请用 sambert 命令。
            """),
        ("sambert", $"""
            sambert     Sambert 语音合成(WebSocket，文本一次性上行的单发协议)
                        --text "…" | --text-file <文件> [--output sambert_out.wav]
                        [--model <下表之一>] [--sample-rate 16000] [--format wav|pcm|mp3]
                        [--volume 50] [--rate 1.0] [--pitch 1.0]
                        [--word-timestamp 1] [--phoneme-timestamp 1] [--stop-timeout 120]
                        可用模型(★ 为默认，全部真机验证)：
                        {ModelLines("sambert")}
                        注一：Sambert 的发音人就是模型名本身，报文里没有 voice 参数，
                        换音色 = 换 --model；文本必须一次交完，没有流式追加(无 continue-task)。
                        注二：仅支持华北2(北京)地域；48kHz 发音人给 --sample-rate 48000。
                        注三：音素级时间戳(--phoneme-timestamp)须与 --word-timestamp 一起开。
            """),
        ("filetrans", $"""
            filetrans   录音文件转写(异步两段式，需公网音频 URL)
                        --file-url <URL> [--model <下表之一>]
                        [--diarization] [--vocabulary-id xxx]
                        可用模型(★ 为默认，全部真机验证)：
                        {ModelLines("filetrans")}
                        注：实时识别的名字(*-streaming / *-message)不能用到这里，
                        会被本地拦下并提示改用 asr。
            """),
        ("flash", $"""
            flash       录音文件转写(Flash 单次同步)
                        --audio <URL|data:|本地文件> [--model <下表之一>] [--stream]
                        本地裸 pcm/wav 必须带 --sample-rate
                        可用模型(★ 为默认，全部真机验证)：
                        {ModelLines("flash")}
            """),
        ("chat", $"""
            chat        实时语音对话(Qwen Realtime 单连接协议)
                        [--audio <文件>] [--output response_24k.pcm]
                        [--model <下表之一>] [--modalities text,audio]
                        [--voice longanfengyue_v3.1] [--instructions <系统提示词>]
                        [--max-history-turns 20] [--tools <JSON数组>] [--no-speech-emotion]
                        [--turn-detection server_vad|smart_turn] [--push-to-talk]
                        [--vad-threshold 0.5] [--vad-silence 800] [--finish-mode wait|no-wait|close]
                        [--wait-response 60]
                        可用模型(★ 为默认，全部真机验证)：
                        {ModelLines("chat")}
            """),
        ("live", $"""
            live        全双工语音会话(Qwen-Audio-Live 第三套事件方言)
                        --audio 16k.pcm [--model qwen-audio-3.1-live] [--output response_24k.pcm]
                        [--front qwen-audio-4.0-realtime-preview] [--voice yunshu]
                        [--delegation client|responses|none] [--responses-model qwen4-max]
                        [--instructions <系统提示词>] [--wait-response 40] [--stop-timeout 15]
                        可用模型(★ 为默认，全部真机验证)：
                        {ModelLines("live")}
                        注一：与 chat 命令互不通用：这一面用 session.input_audio.append 上行、
                        session.close 收尾（回执 session.closed 带最终计费秒）。两面的模型名
                        互斥，传错一面会被本地拦截并指路。
                        注二：前台(--front)二选一且决定轮次模式与音色：4.0-realtime-preview 配
                        duplex+live 音色(yunshu 等)；3.1-realtime-flash 只配 server_vad+_v3.1 音色。
                        不给 --voice 时按 --front 自动补，跨线服务端报 Unsupported voice。
                        注三：按会话秒计费（连接后即计，不足 3 秒按 3 秒），退出行打印定稿秒数；
                        responses 委派的后台 token 账单在后台事件行里。
                        注四：--delegation none 会话能建、能转写，但模型永不开口（真机实测），仅调试用。
                        注五：--text 文本项服务端接受但不触发语音回复，要听回答请 --audio 上行问句。
                        注六：官方口径建议业务空间专属域名；通用域名默认空间真机亦可。
            """),
        ("translate", $"""
            translate   实时翻译(Qwen Realtime 单连接协议)
                        --audio <文件> [--model <下表之一>]
                        [--source zh] [--target en] [--voice <音色>] [--finish-mode ...]
                        [--wait-response 60]
                        可用模型(★ 为默认，全部真机验证)：
                        {ModelLines("translate")}
                        注：qwen3-livetranslate-flash-realtime 与
                        qwen-audio-3.1-livetranslate-* 都已不可用 —— 建会话成功、
                        一推音频就被服务端关掉，译文 0 字节，真机复验于 2026-11-12。
                        目前这一面只有 qwen3.5-livetranslate-flash-realtime。
                        注：全双工语音问答请用 live 命令（qwen-audio-*-live，第三套方言），
                        不要把 Live 的模型名传给 chat/translate。
            """),
        ("models", """
            models      打印本 demo 的真机验证模型清单
                        [--face asr|tts|sambert|filetrans|flash|chat|live|translate] [--names-only]
                        --names-only：只输出可用模型名（一行一个），给脚本和门禁消费。
                        ★ = 对应命令 --model 的默认值；✗ = 已知不可用，列出来是别去试。
            """),
    ];

    private const string FinishModeNote = """
        收尾方式(--finish-mode)：不给则按模型名判定 —— qwen-audio-*-realtime 发 session.finish 后直接断开，
        qwen3.x omni-realtime 只关连接（服务端会拒绝 session.finish），其余等待 session.finished。
        两种都要先等本轮应答出完再收尾（--wait-response，默认 60 秒；0 为不等）：session.finish 一发出
        服务端就停止下发，还没吐完的应答音频会被丢掉，这不是 SDK 丢包。
        """;

    internal static void Usage(string? command)
    {
        Console.WriteLine("""
            百炼(DashScope) C# SDK 示例

            用法: dashscope <command> [选项]      （API Key: --apikey sk-xxx 或环境变量 DASHSCOPE_API_KEY）
            音频约定: 上行 PCM 均为 16kHz / 单声道 / 16bit 小端；Realtime 下行音频为 24kHz PCM。
            """);

        (string Name, string Help)? one = command is null ? null
                : Array.Find(CommandHelps, h => string.Equals(h.Name, command, StringComparison.OrdinalIgnoreCase));

        if (one is null)
        {
            Console.WriteLine();
            Console.WriteLine("命令:");
            foreach (var h in CommandHelps) Console.WriteLine(h.Help);
            Console.WriteLine();
            Console.WriteLine(FinishModeNote);
            Console.WriteLine();
            Console.WriteLine("看单个命令的选项：dashscope <command> --help");
        }
        else
        {
            Console.WriteLine();
            Console.WriteLine(one.Value.Help);
            if (one.Value.Name is "chat" or "translate")
            {
                Console.WriteLine();
                Console.WriteLine(FinishModeNote);
            }
        }
    }
}

/// <summary>极简 "--key value" 参数解析。</summary>
internal sealed class SampleOptions
{
    private readonly Dictionary<string, string> _values = new(StringComparer.Ordinal);
    private readonly HashSet<string> _flags = new(StringComparer.Ordinal);

    public static SampleOptions Parse(IReadOnlyList<string> args)
    {
        var result = new SampleOptions();
        for (int i = 0; i < args.Count; i++)
        {
            if (!args[i].StartsWith("--", StringComparison.Ordinal)) continue; // 非选项 token
            var key = args[i][2..];
            // 后面跟的不是选项时，才作为本选项的值；否则自身是开关
            if (i + 1 < args.Count && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
            {
                result._values[key] = args[++i];
            }
            else
            {
                result._flags.Add(key);
            }
        }
        return result;
    }

    public bool Has(string key) => _values.ContainsKey(key) || _flags.Contains(key);

    public string? Get(string key)
        => _values.TryGetValue(key, out var v) ? v : null;

    public string Get(string key, string defaultValue)
        => _values.TryGetValue(key, out var v) ? v : defaultValue;

    public double GetDouble(string key, double defaultValue)
        => _values.TryGetValue(key, out var v) && double.TryParse(v, NumberStyles.Float,
            CultureInfo.InvariantCulture, out var d) ? d : defaultValue;

    public long GetInt(string key, long defaultValue)
        => _values.TryGetValue(key, out var v) && long.TryParse(v, out var n) ? n : defaultValue;

    /// <summary>
    /// 三态开关：不给 <c>--key</c> 返回 null（参数不下发，由服务端决定），
    /// 给 <c>--key 1/0</c>（也接受 true/false、on/off、yes/no）返回 true/false。
    /// 有些服务端参数「不下发」与「显式下发 false」结果不同，所以不能只用 bool。
    /// </summary>
    public bool? GetTri(string key)
    {
        var v = Get(key);
        if (v is null) return null;
        if (bool.TryParse(v, out var b)) return b;
        return v switch
        {
            "1" or "on" or "yes" => true,
            "0" or "off" or "no" => false,
            _ => throw new ArgumentException($"--{key} 只接受 1/0（或 true/false）：{v}"),
        };
    }

    public string Require(string key)
        => _values.TryGetValue(key, out var v)
            ? v
            : throw new ArgumentException($"缺少必填参数 --{key}");
}
