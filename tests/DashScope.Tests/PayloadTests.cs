// Copyright (c) Alibaba, Inc. and its affiliates.
using System.Reflection;
using System.Text.Json.Nodes;
using DashScope.Internal;
using DashScope.Qwen;
using DashScope.Speech;
using DashScope.Transcription;

namespace DashScope.Tests;

/// <summary>上行报文组包：与 docs/dash_*.md 的协议字段逐项对齐。</summary>
public class PayloadTests
{
    private static JsonObject Parse(string json) => JsonNode.Parse(json)!.AsObject();

    // ---------------- Fun-ASR 实时识别 run-task payload ----------------

    [Fact]
    public void Asr_RunTask_CoreFields()
    {
        var payload = FunAsrSpeechTranscriber.BuildRunTaskPayload(new FunAsrTranscriberOptions
        {
            Model = "fun-asr-realtime",
            Format = "pcm",
            SampleRate = 16000,
        });

        Assert.Equal("audio", payload.At("task_group").AsString());
        Assert.Equal("asr", payload.At("task").AsString());
        Assert.Equal("recognition", payload.At("function").AsString());
        Assert.Equal("fun-asr-realtime", payload.At("model").AsString());
        Assert.True(payload.At("input") is JsonObject);
        Assert.Equal("pcm", payload.At("parameters", "format").AsString());
        Assert.Equal(16000, payload.At("parameters", "sample_rate").AsInt());
    }

    [Fact]
    public void Asr_RunTask_UnsetOptions_AreOmitted()
    {
        var payload = FunAsrSpeechTranscriber.BuildRunTaskPayload(new FunAsrTranscriberOptions());
        foreach (var name in new[]
        {
            "semantic_punctuation_enabled", "max_sentence_silence",
            "multi_threshold_mode_enabled", "intermediate_result_enabled",
            "disfluency_removal_enabled", "keep_dialect", "heartbeat",
            "vocabulary_id", "vocabulary", "language_hints", "special_word_filter",
        })
        {
            Assert.False(payload.At("parameters").Has(name), $"未设置的 {name} 不应下发");
        }
    }

    [Fact]
    public void Asr_RunTask_AllOptionalFields()
    {
        var payload = FunAsrSpeechTranscriber.BuildRunTaskPayload(new FunAsrTranscriberOptions
        {
            Model = "fun-asr-flash-8k-realtime",
            MaxSentenceSilence = 800,
            SemanticPunctuationEnabled = true,
            IntermediateResultEnabled = false,
            VocabularyId = "vocab-1",
            Vocabulary = new Dictionary<string, int> { ["百炼"] = 5, ["通义"] = 50 },
            LanguageHints = new List<string> { "zh" },
            SpeechNoiseThreshold = -1.5f,
            SpecialWordFilter = """{"filter_with_mask":{"words":["敏感词"]}}""",
            ExtraParametersJson = """{"custom_flag":true}""",
        });

        var p = payload.At("parameters");
        Assert.Equal(800, p.At("max_sentence_silence").AsInt());
        Assert.Equal(true, p.At("semantic_punctuation_enabled").AsBool());
        Assert.Equal(false, p.At("intermediate_result_enabled").AsBool());
        Assert.Equal("vocab-1", p.At("vocabulary_id").AsString());
        Assert.Equal(5, p.At("vocabulary", "百炼").AsInt());
        Assert.Equal(50, p.At("vocabulary", "通义").AsInt());
        Assert.Equal("zh", Assert.Single(p.Arr("language_hints")).AsString());
        Assert.Equal(-1.5, p.At("speech_noise_threshold").AsDouble());
        // 字符串形态的内嵌 JSON：原样透传，仍是字符串
        Assert.NotNull(p.At("special_word_filter").AsString());
        // 逃生通道字段平铺合并进 parameters
        Assert.Equal(true, p.At("custom_flag").AsBool());
    }

    [Fact]
    public void Asr_RunTask_SpeechNoiseThresholdBelowMinusTwoOmitted()
    {
        // 协议：仅大于 -2 的值才有意义，-2 表示不下发（与 C++ 一致）
        var payload = FunAsrSpeechTranscriber.BuildRunTaskPayload(
            new FunAsrTranscriberOptions { SpeechNoiseThreshold = -2f });
        Assert.False(payload.At("parameters").Has("speech_noise_threshold"));
    }

    // ---------------- CosyVoice 流式合成 run-task payload ----------------

    [Fact]
    public void Tts_RunTask_CoreFields()
    {
        var payload = CosyVoiceSpeechSynthesizer.BuildRunTaskPayload(new CosyVoiceSynthesizerOptions
        {
            Model = "cosyvoice-v2",
            Voice = "longxiaochun",
            Format = "mp3",
            SampleRate = 22050,
        });

        Assert.Equal("audio", payload.At("task_group").AsString());
        Assert.Equal("tts", payload.At("task").AsString());
        Assert.Equal("SpeechSynthesizer", payload.At("function").AsString());
        Assert.Equal("cosyvoice-v2", payload.At("model").AsString());
        Assert.Equal("PlainText", payload.At("parameters", "text_type").AsString());
        Assert.Equal("longxiaochun", payload.At("parameters", "voice").AsString());
        Assert.Equal("mp3", payload.At("parameters", "format").AsString());
        Assert.Equal(22050, payload.At("parameters", "sample_rate").AsInt());
    }

    // ---------------- Sambert 单发合成 run-task payload ----------------

    [Fact]
    public void Sambert_RunTask_CoreFields()
    {
        var payload = SambertSpeechSynthesizer.BuildRunTaskPayload(new SambertSynthesizerOptions
        {
            Model = "sambert-zhinan-v1",
            Format = "pcm",
            SampleRate = 48000,
            Volume = 60,
            Rate = 1.2,
            Pitch = 0.8,
            WordTimestampEnabled = true,
            PhonemeTimestampEnabled = true,
        }, "床前明月光");

        Assert.Equal("audio", payload.At("task_group").AsString());
        Assert.Equal("tts", payload.At("task").AsString());
        Assert.Equal("SpeechSynthesizer", payload.At("function").AsString());
        Assert.Equal("sambert-zhinan-v1", payload.At("model").AsString());
        // 与 CosyVoice 的分水岭：文本就在这条 run-task 的 input.text 里
        Assert.Equal("床前明月光", payload.At("input", "text").AsString());
        Assert.Equal("PlainText", payload.At("parameters", "text_type").AsString());
        Assert.Equal("pcm", payload.At("parameters", "format").AsString());
        Assert.Equal(48000, payload.At("parameters", "sample_rate").AsInt());
        Assert.Equal(60, payload.At("parameters", "volume").AsInt());
        Assert.Equal(1.2, payload.At("parameters", "rate").AsDouble());
        Assert.Equal(0.8, payload.At("parameters", "pitch").AsDouble());
        Assert.Equal(true, payload.At("parameters", "word_timestamp_enabled").AsBool());
        Assert.Equal(true, payload.At("parameters", "phoneme_timestamp_enabled").AsBool());
        // Sambert 的发音人就是模型名：报文里出现 voice 就是写错了
        Assert.False(payload.At("parameters").Has("voice"));
    }

    [Fact]
    public void Sambert_RunTask_OptionalFieldsOmittedWhenNull()
    {
        var payload = SambertSpeechSynthesizer.BuildRunTaskPayload(new SambertSynthesizerOptions
        {
            Model = "sambert-zhichu-v1",
        }, "文本");

        Assert.False(payload.At("parameters").Has("volume"));
        Assert.False(payload.At("parameters").Has("rate"));
        Assert.False(payload.At("parameters").Has("pitch"));
        // 时间戳开关是显式 false 下发（协议默认 false，写明更稳）
        Assert.Equal(false, payload.At("parameters", "word_timestamp_enabled").AsBool());
        Assert.Equal(false, payload.At("parameters", "phoneme_timestamp_enabled").AsBool());
    }

    [Fact]
    public void Tts_RunTask_AigcFieldsOnlyWhenEnabled()
    {
        var off = CosyVoiceSpeechSynthesizer.BuildRunTaskPayload(new CosyVoiceSynthesizerOptions
        {
            AigcPropagator = "uid-1",
        });
        Assert.Equal(false, off.At("parameters", "enable_aigc_tag").AsBool());
        Assert.False(off.At("parameters").Has("aigc_propagator"));

        var on = CosyVoiceSpeechSynthesizer.BuildRunTaskPayload(new CosyVoiceSynthesizerOptions
        {
            EnableAigcTag = true,
            AigcPropagator = "uid-1",
            AigcPropagateId = "pid-1",
        });
        Assert.Equal(true, on.At("parameters", "enable_aigc_tag").AsBool());
        Assert.Equal("uid-1", on.At("parameters", "aigc_propagator").AsString());
        Assert.Equal("pid-1", on.At("parameters", "aigc_propagate_id").AsString());
    }

    [Fact]
    public void Tts_RunTask_SsmlSeedAndHotFix()
    {
        var payload = CosyVoiceSpeechSynthesizer.BuildRunTaskPayload(new CosyVoiceSynthesizerOptions
        {
            Model = "qwen-audio-3.1-tts-flash",
            EnableSsml = true,
            Seed = 7,
            Rate = 1.5,
            BitRate = 64,
            WordTimestampEnabled = true,
            LanguageHints = new List<string> { "zh" },
            HotFixJson = """{"pronunciation":[{"浏览器":"wan|liu2|qi3"}]}""",
        });

        var p = payload.At("parameters");
        Assert.Equal("qwen-audio-3.1-tts-flash", payload.At("model").AsString());
        Assert.Equal(true, p.At("enable_ssml").AsBool());
        Assert.Equal(true, p.At("word_timestamp_enabled").AsBool());
        Assert.Equal(7, p.At("seed").AsInt());
        Assert.Equal(1.5, p.At("rate").AsDouble());
        Assert.Equal(64, p.At("bit_rate").AsInt());
        // hot_fix 是对象（非字符串）
        Assert.Equal("wan|liu2|qi3", p.At("hot_fix", "pronunciation").Arr()[0].At("浏览器").AsString());
    }

    // ---------------- 录音文件转写（异步）提交 body ----------------

    [Fact]
    public void FileTrans_SubmitBody_CoreFields()
    {
        var body = Parse(FunAsrFileTranscriber.BuildSubmitBody(new FileTranscriptionRequest
        {
            Model = "qwen-audio-3.1-asr-flash-filetrans",
            FileUrls = new List<string> { "https://example.com/a.wav", "https://example.com/b.wav" },
            LanguageHints = new List<string> { "zh", "en" },
            DiarizationEnabled = true,
            SpeakerCount = 3,
            KeepDialect = true,
            Vocabulary = new Dictionary<string, int> { ["专名"] = 2 },
        }));

        Assert.Equal("qwen-audio-3.1-asr-flash-filetrans", body.At("model").AsString());
        Assert.Equal(2, body.At("input", "file_urls").Arr().Count);
        // parameters 恒输出，channel_id 默认 [0]
        Assert.True(body.Has("parameters"));
        Assert.Equal(0, body.At("parameters", "channel_id").Arr()[0].AsInt());
        Assert.Equal(true, body.At("parameters", "diarization_enabled").AsBool());
        Assert.Equal(3, body.At("parameters", "speaker_count").AsInt());
        Assert.Equal(true, body.At("parameters", "keep_dialect").AsBool());
        Assert.Equal(2, body.At("parameters", "vocabulary", "专名").AsInt());
        Assert.Equal(2, body.At("parameters", "language_hints").Arr().Count);
    }

    [Fact]
    public void FileTrans_SubmitBody_ParametersAlwaysPresent_AndSpeakerCountGuarded()
    {
        var body = Parse(FunAsrFileTranscriber.BuildSubmitBody(new FileTranscriptionRequest
        {
            Model = "fun-asr",
            FileUrls = new List<string> { "https://example.com/a.wav" },
            SpeakerCount = 1, // <2 无意义，不下发
        }));

        Assert.Equal(new[] { "model", "input", "parameters" }, body.Keys());
        Assert.False(body.At("parameters").Has("speaker_count"));
        Assert.False(body.At("parameters").Has("diarization_enabled"));
        Assert.Equal("https://example.com/a.wav", body.At("input", "file_urls").Arr()[0].AsString());
    }

    [Fact]
    public void FileTrans_SubmitBody_ContextPassthrough()
    {
        var body = Parse(FunAsrFileTranscriber.BuildSubmitBody(new FileTranscriptionRequest
        {
            Model = "fun-asr",
            FileUrls = new List<string> { "https://example.com/a.wav" },
            Context = new List<ContextMessage>
            {
                new() { Json = """{"role":"user","content":[{"type":"input_text","text":"上一轮"}]}""" },
            },
        }));

        var item = Assert.Single(body.At("input", "context").Arr());
        Assert.Equal("user", item.At("role").AsString());
        Assert.Equal("input_text", item.At("content").Arr()[0].At("type").AsString());
    }

    // ---------------- Flash 单次同步 body ----------------

    [Fact]
    public void Flash_Body_MessagesLayout()
    {
        var body = Parse(FunAsrFlashFileTranscriber.BuildBody(new FlashTranscriptionRequest
        {
            Model = "qwen-audio-3.1-asr-flash",
            Audio = "https://example.com/a.wav",
            Format = "wav",
            SampleRate = 16000,
            KeepDialect = true,
            SpeakerDiarizationEnabled = true,
            Context = new List<FlashContextMessage>
            {
                new() { Role = FlashContextRole.User, Text = "上一轮提问" },
                new() { Role = FlashContextRole.Assistant, Text = "上一轮回答" },
            },
        }, "https://example.com/a.wav"));

        Assert.Equal("qwen-audio-3.1-asr-flash", body.At("model").AsString());
        var messages = body.At("input", "messages").Arr();
        // 上下文在前，含音频的 user 消息必须最后
        Assert.Equal(3, messages.Count);
        Assert.Equal("input_text", messages[0].At("content").Arr()[0].At("type").AsString());
        Assert.Equal("text", messages[1].At("content").Arr()[0].At("type").AsString());
        Assert.Equal("user", messages[2].At("role").AsString());
        var audioContent = messages[2].At("content").Arr()[0];
        Assert.Equal("input_audio", audioContent.At("type").AsString());
        Assert.Equal("https://example.com/a.wav", audioContent.At("input_audio", "data").AsString());

        // sample_rate 协议上是字符串
        Assert.Equal("16000", body.At("parameters", "sample_rate").AsString());
        Assert.Equal("wav", body.At("parameters", "format").AsString());
        Assert.Equal(true, body.At("parameters", "keep_dialect").AsBool());
        Assert.Equal(true, body.At("parameters", "speaker_diarization_enabled").AsBool());
    }

    [Fact]
    public void Flash_Body_ParametersAlwaysPresent()
    {
        var body = Parse(FunAsrFlashFileTranscriber.BuildBody(new FlashTranscriptionRequest
        {
            Model = "fun-asr-flash",
            Audio = "https://example.com/a.wav",
        }, "https://example.com/a.wav"));

        // workspace 专属域名要求 parameters 恒存在（可为空对象）
        Assert.True(body.Has("parameters"));
        Assert.Equal("wav", body.At("parameters", "format").AsString());
        Assert.False(body.At("parameters").Has("sample_rate"));
        Assert.Equal(new[] { "model", "input", "parameters" }, body.Keys());
    }

    // ---------------- Qwen Realtime session.update ----------------

    [Fact]
    public void Qwen_BuildUrl_AppendsModel()
    {
        var url = QwenRealtimeConversation.BuildUrl(
            "wss://dashscope.aliyuncs.com/api-ws/v1/realtime", "qwen-audio-3.1-realtime-plus");
        Assert.Equal("?model=qwen-audio-3.1-realtime-plus", url.Query);
        Assert.Equal("/api-ws/v1/realtime", url.AbsolutePath);

        var withExistingQuery = QwenRealtimeConversation.BuildUrl(
            "ws://127.0.0.1:8080/dashscope/realtime?debug=1", "m 1");
        Assert.Equal("?debug=1&model=m%201", withExistingQuery.Query);
    }

    [Fact]
    public void Qwen_SessionUpdate_ServerVad()
    {
        var update = Parse(QwenRealtimeConversation.BuildSessionUpdate(
            new QwenRealtimeConversationOptions
            {
                Model = "qwen-audio-3.0-realtime-plus",
                Voice = "Tina",
                Instructions = "你是助手",
                MaxHistoryTurns = 40,
                VadSilenceMs = 1000,
            })!);

        Assert.Equal("session.update", update.At("type").AsString());
        Assert.Equal(32, update.At("event_id").AsString()!.Length); // 每帧独立 event_id = 32 位 UUID
        var session = update.At("session");
        Assert.Equal("text", session.At("modalities").Arr()[0].AsString());
        Assert.Equal("Tina", session.At("voice").AsString());
        Assert.Equal("你是助手", session.At("instructions").AsString());
        Assert.Equal(40, session.At("max_history_turns").AsInt());
        Assert.Equal("server_vad", session.At("turn_detection", "type").AsString());
        Assert.Equal(1000, session.At("turn_detection", "silence_duration_ms").AsInt());
        Assert.False(session.Has("enable_speech_emotion"));
    }

    [Fact]
    public void Qwen_SessionUpdate_PushToTalk_WritesExplicitNull()
    {
        // 协议三态：turn_detection 缺失=沿用默认，显式 null 才是 push-to-talk
        var update = Parse(QwenRealtimeConversation.BuildSessionUpdate(
            new QwenRealtimeConversationOptions
            {
                TurnDetectionMode = QwenTurnDetectionMode.PushToTalk,
            })!);

        Assert.True(update.At("session").Has("turn_detection"));
        Assert.Null(update.At("session", "turn_detection"));
    }

    [Fact]
    public void Qwen_SessionUpdate_SmartTurnAndTools()
    {
        var update = Parse(QwenRealtimeConversation.BuildSessionUpdate(
            new QwenRealtimeConversationOptions
            {
                TurnDetectionMode = QwenTurnDetectionMode.SmartTurn,
                ToolsJson = """[{"type":"function","name":"get_weather"}]""",
                EnableSpeechEmotion = true,
            })!);

        var session = update.At("session");
        Assert.Equal("smart_turn", session.At("turn_detection", "type").AsString());
        Assert.Equal("get_weather", session.At("tools").Arr()[0].At("name").AsString());
        Assert.Equal(true, session.At("enable_speech_emotion").AsBool());
    }

    [Fact]
    public void Qwen_Translator_SessionUpdate()
    {
        var update = Parse(QwenLiveTranslator.BuildSessionUpdate(new QwenLiveTranslateOptions
        {
            Model = "qwen3.5-livetranslate-flash-realtime",
            SourceLanguage = "zh",
            TargetLanguage = "en",
            TranscriptionModel = "qwen3-asr-flash-realtime",
            EnableVoiceClone = true,
            VoiceCloneFrequency = "once",
            SkipSameLanguageText = true,
            CorpusPhrases = new Dictionary<string, string> { ["百炼"] = "Model Studio" },
        })!);

        Assert.Equal("session.update", update.At("type").AsString());
        var session = update.At("session");
        Assert.Equal(16000, session.At("sample_rate").AsInt());
        Assert.Equal("pcm", session.At("input_audio_format").AsString());
        Assert.Equal("zh", session.At("input_audio_transcription", "language").AsString());
        Assert.Equal(
            "qwen3-asr-flash-realtime",
            session.At("input_audio_transcription", "model").AsString());
        // 翻译场景恒为 server_vad
        Assert.Equal("server_vad", session.At("turn_detection", "type").AsString());
        Assert.Equal(1000, session.At("turn_detection", "silence_duration_ms").AsInt());
        Assert.Equal("en", session.At("translation", "language").AsString());
        Assert.Equal(true, session.At("translation", "same_language_skip_options", "skip_text").AsBool());
        Assert.Equal(
            "Model Studio",
            session.At("translation", "corpus", "phrases", "百炼").AsString());
        Assert.Equal("once", session.At("voice_clone_options", "frequency").AsString());
    }

    [Fact]
    public void Qwen_Translator_VoiceCloneOffOmitsOptions()
    {
        var update = Parse(QwenLiveTranslator.BuildSessionUpdate(new QwenLiveTranslateOptions
        {
            EnableVoiceClone = false,
            TranscriptionModel = null,
            SourceLanguage = null,
        })!);

        var session = update.At("session");
        Assert.False(session.Has("voice_clone_options"));
        Assert.False(session.Has("input_audio_transcription"));
        Assert.False(session.At("translation").Has("same_language_skip_options"));
    }

    // ---------------- 上行事件帧 ----------------

    [Fact]
    public void Qwen_EventFrames_CarryEventIdAndType()
    {
        var simple = Parse(QwenEventFrames.Simple("session.finish"));
        Assert.Equal("session.finish", simple.At("type").AsString());
        Assert.Equal(32, simple.At("event_id").AsString()!.Length);

        var withBody = Parse(QwenEventFrames.Build("input_audio_buffer.append", w
            => w.WriteString("audio", "aGk=")));
        Assert.Equal("aGk=", withBody.At("audio").AsString());
        Assert.NotEqual(simple.At("event_id").AsString(), withBody.At("event_id").AsString());
    }

    [Fact]
    public void Auth_ResolvesKeyAndRejectsNlsUrl()
    {
        Assert.Equal("sk-x", DashScopeAuth.ResolveApiKey(" sk-x "));
        var nlsUrl = "wss://nls-gateway.cn-shanghai.aliyuncs.com/ws/v1";
        var ex = Assert.Throws<DashScopeException>(
            () => DashScopeAuth.EnsureDashScopeUrl(nlsUrl));
        Assert.Equal(DashScopeErrorCode.ConfigInvalid, ex.Code);
        // 百炼公网与业务空间专属域名均放行
        DashScopeAuth.EnsureDashScopeUrl("wss://dashscope.aliyuncs.com/api-ws/v1/inference");
        DashScopeAuth.EnsureDashScopeUrl("wss://llm-xxx.cn-beijing.maas.aliyuncs.com/api-ws/v1/inference");
    }

    [Fact]
    public void SixClients_RejectNlsUrl()
    {
        const string nls = "wss://nls-gateway.cn-shanghai.aliyuncs.com/ws/v1";
        Assert.Throws<DashScopeException>(() => new FunAsrSpeechTranscriber(
            new FunAsrTranscriberOptions { ApiKey = "sk-test", Url = nls }));
        Assert.Throws<DashScopeException>(() => new CosyVoiceSpeechSynthesizer(
            new CosyVoiceSynthesizerOptions { ApiKey = "sk-test", Url = nls }));
        Assert.Throws<DashScopeException>(() => new QwenRealtimeConversation(
            new QwenRealtimeConversationOptions { ApiKey = "sk-test", Url = nls }));
        Assert.Throws<DashScopeException>(() => new QwenLiveTranslator(
            new QwenLiveTranslateOptions { ApiKey = "sk-test", Url = nls }));

        var http = Assert.Throws<DashScopeException>(() => new FunAsrFileTranscriber(
            new FileTranscriberOptions
            {
                ApiKey = "sk-test",
                Url = "https://nls-gateway.cn-shanghai.aliyuncs.com/api/v1/submit",
            }));
        Assert.Equal(DashScopeErrorCode.ConfigInvalid, http.Code);
        Assert.Throws<DashScopeException>(() => new FunAsrFlashFileTranscriber(
            new FlashFileTranscriberOptions
            {
                ApiKey = "sk-test",
                Url = "https://nls-gateway.cn-shanghai.aliyuncs.com/api/v1/generation",
            }));
    }

    [Fact]
    public void MissingApiKey_ThrowsIllegalParam()
    {
        var saved = Environment.GetEnvironmentVariable(DashScopeAuth.EnvApiKeyVariable);
        try
        {
            Environment.SetEnvironmentVariable(DashScopeAuth.EnvApiKeyVariable, null);
            var ex = Assert.Throws<DashScopeException>(
                () => new FunAsrSpeechTranscriber(new FunAsrTranscriberOptions()));
            Assert.Equal(DashScopeErrorCode.IllegalParam, ex.Code);

            // 环境变量兜底
            Environment.SetEnvironmentVariable(DashScopeAuth.EnvApiKeyVariable, "sk-env");
            using var ok = new FunAsrFileTranscriber(new FileTranscriberOptions());
            Assert.NotNull(ok);
        }
        finally
        {
            Environment.SetEnvironmentVariable(DashScopeAuth.EnvApiKeyVariable, saved);
        }
    }

    [Fact]
    public async Task WrongProtocolModel_IsRejected()
    {
        // Flash 模型走异步两段式、异步模型走 Flash 单次同步，都会被本地路由拦下
        using var asyncClient = new FunAsrFileTranscriber(new FileTranscriberOptions { ApiKey = "sk-test" });
        var ex = await Assert.ThrowsAsync<DashScopeException>(() => asyncClient.SubmitAsync(
            new FileTranscriptionRequest
            {
                Model = "qwen-audio-3.1-asr-flash",
                FileUrls = new List<string> { "https://example.com/a.wav" },
            }));
        Assert.Equal(DashScopeErrorCode.IllegalParam, ex.Code);

        using var flash = new FunAsrFlashFileTranscriber(
            new FlashFileTranscriberOptions { ApiKey = "sk-test" });
        var ex2 = await Assert.ThrowsAsync<DashScopeException>(() => flash.TranscribeAsync(
            new FlashTranscriptionRequest { Model = "fun-asr", Audio = "https://example.com/a.wav" }));
        Assert.Equal(DashScopeErrorCode.IllegalParam, ex2.Code);
    }

    [Fact]
    public async Task StateGuard_AudioBeforeStartAndStopWithoutStart()
    {
        await using var asr = new FunAsrSpeechTranscriber(
            new FunAsrTranscriberOptions { ApiKey = "sk-test" });
        Assert.Equal(DashScopeErrorCode.StateInvalid,
            (await Assert.ThrowsAsync<DashScopeException>(() => asr.SendAudioAsync(new byte[640]))).Code);
        Assert.Equal(DashScopeErrorCode.StateInvalid,
            (await Assert.ThrowsAsync<DashScopeException>(() => asr.StopAsync())).Code);

        await using var tts = new CosyVoiceSpeechSynthesizer(
            new CosyVoiceSynthesizerOptions { ApiKey = "sk-test" });
        Assert.Equal(DashScopeErrorCode.StateInvalid,
            (await Assert.ThrowsAsync<DashScopeException>(() => tts.SendTextAsync("文本"))).Code);

        await using var chat = new QwenRealtimeConversation(
            new QwenRealtimeConversationOptions { ApiKey = "sk-test" });
        Assert.Equal(DashScopeErrorCode.StateInvalid,
            (await Assert.ThrowsAsync<DashScopeException>(() => chat.AppendAudioAsync(new byte[640]))).Code);
    }
}

/// <summary>版本与 User-Agent：版本单一来源、平台按实际判定。</summary>
public class UserAgentTests
{
    [Fact]
    public void Version_ComesFromAssemblyMetadata()
    {
        var info = typeof(DashScopeInfo).Assembly
            .GetCustomAttribute<System.Reflection.AssemblyInformationalVersionAttribute>()!
            .InformationalVersion;
        Assert.Equal(info.Split('+')[0], DashScopeInfo.Version);
        Assert.Matches(@"^\d+\.\d+\.\d+", DashScopeInfo.Version);
    }

    [Fact]
    public void SdkClient_MatchesOtherLanguageSdkShape()
    {
        // 网关按 x-dashscope 前缀透传给后端服务，取值须与 java-sdk/2.23.0/audio、
        // python-sdk/1.27.6/audio 同形：语言-sdk/版本/模态。
        Assert.Equal("x-dashscope-sdk-client", DashScopeInfo.SdkClientHeader);
        Assert.Matches(@"^csharp-sdk/\d+\.\d+\.\d+(-[0-9A-Za-z.]+)?/audio$", DashScopeInfo.SdkClient);
        Assert.Equal($"csharp-sdk/{DashScopeInfo.Version}/audio", DashScopeInfo.SdkClient);
        // 版本号只有一个来源：程序集元数据，不能与 UA 里的版本漂移
        Assert.Contains($"version/{DashScopeInfo.Version}", DashScopeInfo.UserAgent);
    }

    [Fact]
    public void UserAgent_DescribesActualPlatform()
    {
        var expected = OperatingSystem.IsMacOS() ? "macos"
            : OperatingSystem.IsWindows() ? "windows"
            : OperatingSystem.IsLinux() ? "linux" : "unknown";
        Assert.Contains($"platform/{expected}", DashScopeInfo.UserAgent);
        Assert.DoesNotContain("macruntime", DashScopeInfo.UserAgent); // 不再谎报宿主类型
        Assert.Contains($"version/{DashScopeInfo.Version}", DashScopeInfo.UserAgent);
        Assert.Contains($"framework/net{Environment.Version.Major}", DashScopeInfo.UserAgent);
    }
}
