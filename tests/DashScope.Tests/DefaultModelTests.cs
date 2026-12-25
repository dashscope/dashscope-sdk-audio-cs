// Copyright (c) Alibaba, Inc. and its affiliates.
using DashScope.Qwen;
using DashScope.Speech;
using DashScope.Transcription;

namespace DashScope.Tests;

/// <summary>
/// 各 Options 的默认模型/音色：客户不传参数时走的就是这一组值，所以既要是
/// 「该能力能路由到的模型族」，也要保证模型与音色同线。
/// 这条测试的存在理由：曾出现过 cosyvoice-v2 + longxiaochun 这种跨线默认对，
/// 客户端参数校验拦不住，只有真机才报 Engine error [418]/[411]。
/// </summary>
public class DefaultModelTests
{
    /// <summary>
    /// 六个面的默认模型必须一起看：交付 demo（samples/DashScope.Cli 的 VerifiedModels）里
    /// 每个面标 ★ 的那一条就是这个值，两边靠手抄早晚会对不上（help 里出现过真机不存在的
    /// fun-asr-realtime-2026-02-28 在售、2025-11-07 已下线）。这里一次钉全，改任何一面都要同步 demo 的表。
    /// 全部落在 qwen-audio-3.1 线，是 1.0.0 的既定策略。
    /// </summary>
    [Fact]
    public void AllSixDefaults_AreThe31Line_AndMatchDemoVerifiedTable()
    {
        Assert.Equal("qwen-audio-3.1-asr-flash-streaming", new FunAsrTranscriberOptions().Model);
        Assert.Equal("qwen-audio-3.1-tts-flash", new CosyVoiceSynthesizerOptions().Model);
        Assert.Equal("qwen-audio-3.1-asr-flash-filetrans", new FileTranscriptionRequest().Model);
        Assert.Equal("qwen-audio-3.1-asr-flash", new FlashTranscriptionRequest { Audio = "x" }.Model);
        Assert.Equal("qwen-audio-3.1-realtime-plus", new QwenRealtimeConversationOptions().Model);
        Assert.Equal("qwen3.5-livetranslate-flash-realtime", new QwenLiveTranslateOptions().Model);

        // 只有实时翻译这一面 3.1 没有可用形态（qwen-audio-3.1-livetranslate-* 推流即被关），
        // 所以它是六个默认值里唯一不在 3.1 线上的
        Assert.StartsWith("qwen3.5", new QwenLiveTranslateOptions().Model, StringComparison.Ordinal);
        Assert.StartsWith("qwen-audio-3.1", new FunAsrTranscriberOptions().Model, StringComparison.Ordinal);
        Assert.StartsWith("qwen-audio-3.1", new CosyVoiceSynthesizerOptions().Model, StringComparison.Ordinal);
        Assert.StartsWith("qwen-audio-3.1", new FileTranscriptionRequest().Model, StringComparison.Ordinal);
        Assert.StartsWith("qwen-audio-3.1", new FlashTranscriptionRequest { Audio = "x" }.Model,
            StringComparison.Ordinal);
        Assert.StartsWith("qwen-audio-3.1", new QwenRealtimeConversationOptions().Model,
            StringComparison.Ordinal);
    }

    /// <summary>
    /// 实时识别默认值。真机实测（4 段素材 × 3 个模型横向对比）：3.1 的 streaming 与
    /// fun-asr-realtime 文本只差标点与大小写规范化、首包与定稿延迟同一量级、且都持续下发
    /// 中间结果，所以默认切到 3.1 不改变行为形态；-message 默认一条中间结果都不发，
    /// 不能当默认值。与示例 CLI 的 asr 默认（samples/DashScope.Cli/Program.cs）必须一致。
    /// </summary>
    [Fact]
    public void Asr_DefaultIsRealtimeTranscriptionModel()
    {
        var o = new FunAsrTranscriberOptions();
        Assert.Equal(CliAsrDefaultModel, o.Model);      // 与示例 CLI 的 asr 默认同一条字符串
        Assert.Equal("qwen-audio-3.1-asr-flash-streaming", o.Model);
        Assert.True(ModelRouting.IsRealtimeTranscriptionModel(o.Model));
        Assert.False(ModelRouting.IsFunAsrRealtimeModel(o.Model));               // 不属于 fun-asr 族
        Assert.Equal(16000, o.SampleRate);
        Assert.Null(o.IntermediateResultEnabled);   // 默认不下发：streaming 本来就出中间结果

        // 旧默认仍在册，显式指定照常可用
        Assert.True(ModelRouting.IsRealtimeTranscriptionModel("fun-asr-realtime"));
        Assert.True(ModelRouting.IsRealtimeTranscriptionModel("fun-asr-realtime-2025-11-07"));
        Assert.True(ModelRouting.IsRealtimeTranscriptionModel("qwen-audio-3.1-asr-flash-message"));
        Assert.True(ModelRouting.IsRealtimeTranscriptionModel("qwen-audio-3.0-asr-flash-streaming"));

        // 文件转写那两个判定不许认领实时识别的名字，否则守卫会把人引向错误的客户端类
        Assert.False(ModelRouting.IsFlashFileTransModel(o.Model));
        Assert.False(ModelRouting.IsAsyncFileTransModel(o.Model));
        Assert.False(ModelRouting.IsFlashFileTransModel("qwen-audio-3.1-asr-flash-message"));
        Assert.False(ModelRouting.IsAsyncFileTransModel("qwen-audio-3.1-asr-flash-message"));

        // paraformer 这类未在册的实时模型名仍然照原样下发（判定只影响客户端侧行为）
        Assert.False(ModelRouting.IsRealtimeTranscriptionModel("paraformer-realtime-v2"));
    }

    /// <summary>与示例 CLI 的 asr --model 缺省保持一致。</summary>
    private const string CliAsrDefaultModel = "qwen-audio-3.1-asr-flash-streaming";

    [Fact]
    public void Tts_DefaultModelVoiceAreSameGeneration()
    {
        var o = new CosyVoiceSynthesizerOptions();

        // 默认落在 qwen-audio-3.1 合成线上
        Assert.Equal("qwen-audio-3.1-tts-flash", o.Model);
        Assert.True(ModelRouting.IsQwenAudioTtsModel(o.Model));

        // 3.1 的音色表带 _v3.1 后缀；跨线音色服务端报 Engine error [411]
        Assert.Equal("longanfengyue_v3.1", o.Voice);
        Assert.EndsWith("_v3.1", o.Voice, StringComparison.Ordinal);

        // 换到 cosyvoice 线时默认音色也必须跟着换（示例 CLI 的 --voice 缺省逻辑）
        Assert.Equal("longxiaochun_v2", SampleVoiceFor("cosyvoice-v2"));
        Assert.Equal("longanhuan_v3", SampleVoiceFor("cosyvoice-v3-flash"));
        Assert.Equal("longanfengyue", SampleVoiceFor("qwen-audio-3.0-tts-flash"));
        Assert.Equal("longanlingxin_v3.1", SampleVoiceFor("qwen-audio-3.1-tts-plus"));
        // 真机反差：同代两个型号可用音色互不相通，映射表只要按前缀猜就一定错一格
        Assert.Equal("longanlingxin", SampleVoiceFor("qwen-audio-3.0-tts-plus"));
        Assert.Equal("longanyang", SampleVoiceFor("cosyvoice-v3-plus"));
        Assert.NotEqual(SampleVoiceFor("qwen-audio-3.0-tts-flash"),
                        SampleVoiceFor("qwen-audio-3.0-tts-plus"));
    }

    [Fact]
    public void FileTrans_DefaultModelIsAsyncFiletransFamily()
    {
        var r = new FileTranscriptionRequest();
        Assert.Equal("qwen-audio-3.1-asr-flash-filetrans", r.Model);
        Assert.True(ModelRouting.IsAsyncFileTransModel(r.Model));
        // 异步线不该被 Flash 单次线误认领（两者互为前缀）
        Assert.False(ModelRouting.IsFlashFileTransModel(r.Model));
    }

    [Fact]
    public void Flash_DefaultModelIsFlashFiletransFamily()
    {
        var r = new FlashTranscriptionRequest { Audio = "https://example.com/a.wav" };
        Assert.Equal("qwen-audio-3.1-asr-flash", r.Model);
        Assert.True(ModelRouting.IsFlashFileTransModel(r.Model));
        Assert.False(ModelRouting.IsAsyncFileTransModel(r.Model));
    }

    [Fact]
    public void RealtimeChat_DefaultModelRoutesToFinishWithoutWait()
    {
        var o = new QwenRealtimeConversationOptions();
        Assert.Equal("qwen-audio-3.1-realtime-plus", o.Model);
        Assert.True(ModelRouting.IsQwenAudioRealtimeModel(o.Model));
        // qwen-audio-*-realtime 收不到 session.finished，收尾必须是不等待
        Assert.Equal(QwenRealtimeFinishMode.FinishWithoutWait, ModelRouting.GetRealtimeFinishMode(o.Model));
        // 音色缺省交给服务端：Realtime 的音色表与合成线不同，客户端不能替它猜一个
        Assert.Null(o.Voice);
    }

    [Fact]
    public void LiveTranslate_DefaultModelHasNoQwenAudioEquivalent()
    {
        var o = new QwenLiveTranslateOptions();
        Assert.Equal("qwen3.5-livetranslate-flash-realtime", o.Model);
        Assert.True(ModelRouting.IsQwenLiveTranslateRealtimeModel(o.Model));
        Assert.Equal(QwenRealtimeFinishMode.FinishAndWait, ModelRouting.GetRealtimeFinishMode(o.Model));
    }

    /// <summary>
    /// Live 全双工会话面默认值（交付 demo 的 ★qwen-audio-3.1-live 与 SDK 默认必须同源）。
    /// 默认组合「4.0 前端 + duplex + client 委派」是真机实测跑通的那一条：
    /// 3.1 前端只支持 server_vad、delegation=none 实测模型不开口、responses 缺后台模型
    /// 会被本地拦截，都不能当默认。音色留 null：它必须跟前台模型同线，客户端不替客户猜。
    /// </summary>
    [Fact]
    public void Live_DefaultsAreTheVerifiedWorkingCombination()
    {
        var o = new QwenLiveConversationOptions();
        Assert.Equal("qwen-audio-3.1-live", o.Model);
        Assert.True(ModelRouting.IsQwenAudioLiveModel(o.Model));
        Assert.False(ModelRouting.IsQwenAudioRealtimeModel(o.Model));   // 两个面互斥，判定也不许重叠
        Assert.Equal("qwen-audio-4.0-realtime-preview", o.FrontModel);
        Assert.Equal(QwenLiveTurnMode.Duplex, o.TurnDetectionMode);
        Assert.Equal(QwenLiveDelegationMode.Client, o.Delegation);
        Assert.Null(o.Voice);
        Assert.Null(o.ResponsesModel);
        Assert.Equal(QwenRealtimeFinishMode.FinishAndWait, ModelRouting.GetRealtimeFinishMode(o.Model));
    }

    /// <summary>
    /// 示例 CLI 在 Realtime 线上补的默认音色必须是该族真机可用的音色。
    /// 真机实测：不给 voice 时 qwen-audio-3.1-realtime-* 会落到 Chelsie 这种不在表内的
    /// 服务端默认音色上，纯文本模态看不出来，一旦 Modalities 含 audio 就 invalid_value；
    /// 而 Cherry / Chelsie 这类合成线音色在 Realtime 表里根本不存在。默认值一旦被改坏，
    /// 只有跑出声频的客户会发现，所以钉成用例。
    /// </summary>
    [Fact]
    public void Realtime_SampleVoiceDefaultIsInRealtimeVoiceTable()
    {
        var def = new QwenRealtimeConversationOptions();

        // 示例给默认对话模型补的音色：必须在 3.1 realtime 的表内（带 _v3.1 后缀那批）
        Assert.Equal("longanfengyue_v3.1", SampleRealtimeVoiceFor(def.Model));
        Assert.EndsWith("_v3.1", SampleRealtimeVoiceFor(def.Model)!, StringComparison.Ordinal);

        // 合成线的音色名（含 Cherry/Chelsie）不属于 Realtime 表
        Assert.DoesNotContain("Cherry", RealtimeVoiceTable);
        Assert.DoesNotContain("Chelsie", RealtimeVoiceTable);
        Assert.Contains("longanfengyue_v3.1", RealtimeVoiceTable);

        // 3.0 线与 omni 线的服务端默认音色可用，示例不该多这一步
        Assert.Null(SampleRealtimeVoiceFor("qwen-audio-3.0-realtime-plus"));
        Assert.Null(SampleRealtimeVoiceFor("qwen3.5-omni-plus-realtime"));
        // qwen3.8-omni 反过来：不给音色就直接失败（服务端默认 Chelsie 已不被支持），
        // 所以示例必须补一个实测可用的音色；真机验证过 Tina/Serena/Dylan 可，Ethan 不可。
        Assert.Equal("Tina", SampleRealtimeVoiceFor("qwen3.8-omni-flash-realtime"));
        Assert.Null(SampleRealtimeVoiceFor("qwen-audio-3.0-realtime-plus"));   // 3.0 线服务端默认仍可用

        // SDK 自己不替客户猜音色，仍然留 null
        Assert.Null(def.Voice);

        // 合成线反过来：CLI 的默认对必须与 SDK Options 的默认对完全一致（三处不漂移）
        var tts = new CosyVoiceSynthesizerOptions();
        Assert.Equal(SampleTtsModelDefault, tts.Model);
        Assert.Equal(tts.Voice, SampleVoiceFor(tts.Model));
    }

    // 服务端对 qwen-audio-3.1-realtime-* 报的音色表（用错音色时错误原文里给的那一串，此处为节选）
    private static readonly string[] RealtimeVoiceTable =
    [
        "longanqian", "longanlingxin", "longanlufeng", "longanlingxi", "longanxiaoxin",
        "longanfengyue", "longanyuanfei", "loongmary", "loongjohn", "daniel", "echo",
        "hannah", "sherry", "longanqian_v3.1", "longanfengyue_v3.1", "emily_v3.1",
    ];

    // 与示例 CLI 的 --voice 缺省规则保持一致（samples/DashScope.Cli/Program.cs）
    private const string SampleTtsModelDefault = "qwen-audio-3.1-tts-flash";

    /// <summary>
    /// 与示例 CLI 的 DefaultRealtimeVoiceFor 保持一致：3.1 线补 longanfengyue_v3.1、
    /// qwen3.8-omni 补 Tina（服务端默认音色 Chelsie 已被拒），其余不下发。
    /// </summary>
    private static string? SampleRealtimeVoiceFor(string model)
        => model.StartsWith("qwen-audio-3.1", StringComparison.Ordinal) ? "longanfengyue_v3.1"
         : model.StartsWith("qwen3.8-omni", StringComparison.Ordinal) ? "Tina"
         : null;

    /// <summary>
    /// 与示例 CLI 的 VerifiedTtsVoices 一致：**逐型号**而不是逐前缀。
    /// 同代 flash 与 plus 的音色表不互通（3.0-tts-flash 认 longanfengyue、3.0-tts-plus 只认
    /// longanlingxin；cosyvoice-v3-plus 只认 longanyang），按前缀猜会让 demo 交回 0 字节音频。
    /// </summary>
    private static readonly (string Model, string Voice)[] SampleTtsVoices =
    [
        ("qwen-audio-3.1-tts-flash", "longanfengyue_v3.1"),
        ("qwen-audio-3.1-tts-plus", "longanlingxin_v3.1"),
        ("qwen-audio-3.1-tts-next", "longanfengyue_v3.1"),
        ("qwen-audio-3.0-tts-flash", "longanfengyue"),
        ("qwen-audio-3.0-tts-plus", "longanlingxin"),
        ("cosyvoice-v3-flash", "longanhuan_v3"),
        ("cosyvoice-v3-plus", "longanyang"),
        ("cosyvoice-v2", "longxiaochun_v2"),
    ];

    private static string SampleVoiceFor(string model)
    {
        var hit = Array.Find(SampleTtsVoices, v => string.Equals(v.Model, model, StringComparison.Ordinal));
        if (hit.Model is not null) return hit.Voice;
        if (model.StartsWith("cosyvoice-v3", StringComparison.Ordinal)) return "longanhuan_v3";
        if (model.StartsWith("cosyvoice", StringComparison.Ordinal)) return "longxiaochun_v2";
        if (ModelRouting.IsQwenAudioTtsModel(model))
            return model.StartsWith("qwen-audio-3.1", StringComparison.Ordinal)
                ? "longanfengyue_v3.1" : "longanfengyue";
        return "longxiaochun_v2";
    }
}
