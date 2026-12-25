// Copyright (c) Alibaba, Inc. and its affiliates.
using DashScope.Transcription;

namespace DashScope.Tests;

/// <summary>模型名路由算法（复刻 C++ IsModelMatchWithDate / IsQwenAudioModelMatch）。</summary>
public class ModelRoutingTests
{
    [Theory]
    // 异步两段式（POST X-DashScope-Async + 轮询）
    [InlineData("fun-asr", true, false)]
    [InlineData("fun-asr-2025-11-07", true, false)]
    [InlineData("fun-asr-mtl", true, false)]
    [InlineData("qwen-audio-3.0-asr-flash-filetrans", true, false)]
    [InlineData("qwen-audio-3.0-asr-flash-filetrans-2025-11-07", true, false)]
    [InlineData("qwen-audio-3.1-asr-flash-filetrans", true, false)]
    // Flash 单次同步（POST multimodal-generation）
    [InlineData("fun-asr-flash", false, true)]
    [InlineData("fun-asr-flash-2026-06-15", false, true)]
    [InlineData("qwen-audio-3.0-asr-flash", false, true)]
    [InlineData("qwen-audio-3.1-asr-flash", false, true)]
    [InlineData("qwen-audio-3.1-asr-flash-2026-10-01", false, true)]
    [InlineData("qwen-audio-4.0.1-asr-flash", false, true)]
    // 互斥校验：互为前缀不能误判
    [InlineData("fun-asr-pro", false, false)]  // 非日期后缀的未知名：两个正向判定都不认领
    [InlineData("paraformer-v2", false, false)]   // 两个客户端都不认领
    // 3.1 的实时识别名字长得像 Flash（asr-flash-streaming / -message），但只在 task 双工协议上存在，
    // 文件转写两个判定都不许认领——否则守卫文案会把客户引向另一个文件转写客户端类
    [InlineData("qwen-audio-3.1-asr-flash-streaming", false, false)]
    [InlineData("qwen-audio-3.1-asr-flash-message", false, false)]
    [InlineData("qwen-audio-3.0-asr-flash-streaming", false, false)]
    [InlineData("qwen-audio-3.1-asr-flash-streaming-2026-10-01", false, false)]
    public void Routing(string model, bool async, bool flash)
    {
        Assert.Equal(async, FunAsrModelRouting.IsAsyncFileTransModel(model));
        Assert.Equal(flash, FunAsrModelRouting.IsFlashFileTransModel(model));
    }

    /// <summary>
    /// 实时识别（task 双工协议）族。真机探测：-streaming / -message 在 wss /api-ws/v1/inference
    /// 上出结果；同一批名字在 Flash HTTP 与异步提交上分别被 ModelNotFound 与 url error 拒绝。
    /// paraformer 之类未在册的实时模型不在这里——判定只描述 SDK 已知的族归属，
    /// 未知名照样原名下发。
    /// 注意这里认的是**命名规则**，不等于服务端有货：2026-11-12 平台清单 + 真机确认
    /// fun-asr-realtime-2026-02-28 / fun-asr-flash-8k-realtime-2026-01-28 在售，
    /// 而 fun-asr-realtime-2025-11-07 / paraformer-realtime-2022-08-24 已下线（Model not exist.）。
    /// 规则本身不按快照白名单收口：新快照上线不需要改 SDK，旧快照也不会被本地误判成非法名字。
    /// </summary>
    [Theory]
    [InlineData("fun-asr-realtime", true)]
    [InlineData("fun-asr-realtime-2025-11-07", true)]
    [InlineData("qwen-audio-3.1-asr-flash-streaming", true)]
    [InlineData("qwen-audio-3.1-asr-flash-message", true)]
    [InlineData("qwen-audio-3.0-asr-flash-streaming", true)]
    [InlineData("qwen-audio-3.1-asr-flash-streaming-2026-10-01", true)]
    [InlineData("qwen-audio-3.1-asr-flash", false)]            // Flash 文件转写
    [InlineData("qwen-audio-3.1-asr-flash-filetrans", false)]  // 异步文件转写
    [InlineData("qwen3-asr-flash-realtime", false)]            // Realtime 单连接协议，不是 task 协议
    [InlineData("paraformer-realtime-v2", false)]               // 未在册
    [InlineData("fun-asr-flash", false)]
    public void RealtimeTranscription(string model, bool expected)
        => Assert.Equal(expected, ModelRouting.IsRealtimeTranscriptionModel(model));

    [Theory]
    [InlineData("qwen-audio-3.1-asr-flash-filetrans", "asr-flash-filetrans", true)]
    [InlineData("qwen-audio-3.1-asr-flash-filetrans", "asr-flash", false)] // 必须先匹配 -filetrans
    [InlineData("qwen-audio--asr-flash", "asr-flash", false)]              // 版本段为空
    [InlineData("qwen-audio-x-asr-flash", "asr-flash", false)]             // 版本段非数字
    [InlineData("qwen-audio-3.0-asr-flash-plus", "asr-flash", false)]      // 后缀含字母
    public void QwenAudioMatching(string model, string suffix, bool expected)
        => Assert.Equal(expected, FunAsrModelRouting.MatchQwenAudio(model, suffix));

    [Theory]
    [InlineData("fun-asr", "fun-asr", true)]
    [InlineData("fun-asr-2025-11-07", "fun-asr", true)]
    [InlineData("fun-asr-", "fun-asr", false)]
    [InlineData("fun-asr-flash", "fun-asr", false)]
    public void DateSuffixMatching(string model, string basis, bool expected)
        => Assert.Equal(expected, FunAsrModelRouting.MatchWithDate(model, basis));

    [Fact]
    public void UnrecognizedModel_IsNotClaimedByEitherPositivePredicate()
    {
        // C++ 的 dispatch 里未识别名走异步 default 分支（见 HttpFlowTests 的放行用例），
        // 但两个正向判定都不认领，避免 Flash 客户端误收。
        Assert.False(FunAsrModelRouting.IsAsyncFileTransModel("fun-asr-pro"));
        Assert.False(FunAsrModelRouting.IsFlashFileTransModel("fun-asr-pro"));
    }
}

/// <summary>
/// 各能力族归属与 Realtime 收尾协议判定。收尾方式的依据是真机实测：
/// qwen-audio-*-realtime 接受 session.finish 但不回 session.finished；
/// qwen3.x omni-realtime 直接拒绝 session.finish（Invalid value）。
/// </summary>
public class ModelFamilyTests
{
    [Theory]
    // qwen-audio 实时对话：基名与作品变体都要认（默认 qwen-audio-3.1-realtime-plus）
    [InlineData("qwen-audio-3.1-realtime-plus", true)]
    [InlineData("qwen-audio-3.1-realtime-flash", true)]
    [InlineData("qwen-audio-3.1-realtime", true)]
    [InlineData("qwen-audio-3.0-realtime", true)]
    [InlineData("qwen-audio-3.0-realtime-plus", true)]
    [InlineData("qwen-audio-3.0-realtime-2026-01-01", true)]
    [InlineData("qwen-audio-3.5-realtime-plus-2026-01-01", true)]
    [InlineData("qwen-audio-realtime", false)]           // 缺版本段
    [InlineData("qwen-audio-3.0-asr-flash", false)]      // 文件转写族
    [InlineData("qwen-audio-3.0-tts-flash", false)]      // 语音合成族
    [InlineData("fun-audiochat", false)]                 // C++ SDK 内部枚举名，非服务端模型名
    public void QwenAudioRealtime(string model, bool expected)
        => Assert.Equal(expected, ModelRouting.IsQwenAudioRealtimeModel(model));

    [Theory]
    [InlineData("qwen-audio-3.0-tts-flash", true)]
    [InlineData("qwen-audio-3.0-tts", true)]
    [InlineData("qwen-audio-3.0-tts-flash-2026-01-01", true)]
    [InlineData("cosyvoice-v2", false)]
    public void QwenAudioTts(string model, bool expected)
        => Assert.Equal(expected, ModelRouting.IsQwenAudioTtsModel(model));

    /// <summary>
    /// Live 全双工会话族（第三套事件方言）。命名规则含作品变体与日期快照；
    /// 关键反例是 *-realtime：它既是对话面入口、又是 Live 的前台模型名（session.model），
    /// 但绝不能被 Live 的 URL 路由认领。
    /// </summary>
    [Theory]
    [InlineData("qwen-audio-3.1-live", true)]
    [InlineData("qwen-audio-3.1-live-2026-11-20", true)]
    [InlineData("qwen-audio-4.0-live-preview", true)]
    [InlineData("qwen-audio-3.1-realtime-plus", false)]
    [InlineData("qwen-audio-3.1-realtime-flash", false)]
    [InlineData("qwen-audio-3.1-tts-flash", false)]
    [InlineData("qwen3.5-livetranslate-flash-realtime", false)]  // 翻译族名字里带 live，但不是 -live 结尾形态
    public void QwenAudioLive(string model, bool expected)
        => Assert.Equal(expected, ModelRouting.IsQwenAudioLiveModel(model));

    [Theory]
    [InlineData("cosyvoice-v1", true)]
    [InlineData("cosyvoice-v2", true)]
    [InlineData("cosyvoice-v3-flash", true)]
    [InlineData("qwen-audio-3.0-tts-flash", false)]
    public void CosyVoice(string model, bool expected)
        => Assert.Equal(expected, ModelRouting.IsCosyVoiceModel(model));

    [Theory]
    [InlineData("sambert-zhichu-v1", true)]
    [InlineData("sambert-zhimiao-emo-v1", true)]
    [InlineData("sambert-beth-v1", true)]
    [InlineData("sambert-zhichu-v2", false)]   // 命名规则只认在册的 -v1 线
    [InlineData("cosyvoice-v2", false)]
    public void Sambert(string model, bool expected)
        => Assert.Equal(expected, ModelRouting.IsSambertModel(model));

    [Theory]
    [InlineData("fun-asr-realtime", true)]
    [InlineData("fun-asr-realtime-2025-11-07", true)]
    [InlineData("fun-asr", false)]
    [InlineData("fun-asr-flash", false)]
    public void FunAsrRealtime(string model, bool expected)
        => Assert.Equal(expected, ModelRouting.IsFunAsrRealtimeModel(model));

    [Theory]
    [InlineData("qwen3-omni-flash-realtime", true)]
    [InlineData("qwen3.5-omni-plus-realtime", true)]
    [InlineData("qwen3.5-omni-flash-realtime", true)]
    [InlineData("qwen3.5-omni-plus-realtime-2026-03-15", true)]
    [InlineData("qwen-omni-turbo-latest", true)]
    [InlineData("qwen3.5-omni-plus", false)]             // 非 realtime：HTTP 多模态对话
    [InlineData("qwen-audio-3.0-realtime-plus", false)]  // audio 族不算 omni
    public void QwenOmniRealtime(string model, bool expected)
        => Assert.Equal(expected, ModelRouting.IsQwenOmniRealtimeModel(model));

    [Theory]
    [InlineData("qwen3-asr-flash-realtime", true)]
    [InlineData("qwen3-asr-flash-realtime-2026-01-01", true)]
    [InlineData("qwen3-livetranslate-flash-realtime", false)]
    [InlineData("qwen-audio-3.0-asr-flash", false)]
    public void QwenAsrRealtime(string model, bool expected)
        => Assert.Equal(expected, ModelRouting.IsQwenAsrRealtimeModel(model));

    [Theory]
    [InlineData("qwen3-livetranslate-flash-realtime", true)]
    [InlineData("qwen3.5-livetranslate-flash-realtime", true)]
    [InlineData("qwen3-asr-flash-realtime", false)]
    public void QwenLiveTranslateRealtime(string model, bool expected)
        => Assert.Equal(expected, ModelRouting.IsQwenLiveTranslateRealtimeModel(model));

    [Theory]
    // 族 → 收尾方式
    [InlineData("qwen-audio-3.1-realtime-plus", QwenRealtimeFinishMode.FinishWithoutWait)]
    [InlineData("qwen-audio-3.1-realtime-flash", QwenRealtimeFinishMode.FinishWithoutWait)]
    [InlineData("qwen-audio-3.0-realtime-plus", QwenRealtimeFinishMode.FinishWithoutWait)]
    [InlineData("qwen3.5-omni-plus-realtime", QwenRealtimeFinishMode.CloseOnly)]
    [InlineData("qwen3-omni-flash-realtime", QwenRealtimeFinishMode.CloseOnly)]
    [InlineData("qwen3-asr-flash-realtime", QwenRealtimeFinishMode.FinishAndWait)]
    [InlineData("qwen3.5-livetranslate-flash-realtime", QwenRealtimeFinishMode.FinishAndWait)]
    // 未知名保守取 FinishAndWait（服务端若以关连接代替回执，仍按正常结束收敛）
    [InlineData("qwen-audio-9.9-realtime-next", QwenRealtimeFinishMode.FinishWithoutWait)]
    [InlineData("some-future-model", QwenRealtimeFinishMode.FinishAndWait)]
    public void FinishModeByModel(string model, QwenRealtimeFinishMode expected)
        => Assert.Equal(expected, ModelRouting.GetRealtimeFinishMode(model));

    [Theory]
    [InlineData("qwen-audio-3.0-realtime-plus", true)]
    [InlineData("qwen3.5-omni-plus-realtime", true)]
    [InlineData("qwen3-asr-flash-realtime", true)]
    [InlineData("qwen3-livetranslate-flash-realtime", true)]
    [InlineData("fun-asr-realtime", false)]          // 任务协议，不是 Realtime 单连接协议
    [InlineData("cosyvoice-v2", false)]
    public void KnownRealtime(string model, bool expected)
        => Assert.Equal(expected, ModelRouting.IsKnownRealtimeModel(model));

    [Fact]
    public void Families_AreDisjoint()
    {
        // 同一模型名不应被多个能力族同时认领
        string[] models =
        [
            "fun-asr", "fun-asr-2025-11-07", "fun-asr-mtl", "fun-asr-realtime", "fun-asr-flash",
            "fun-asr-flash-2026-06-15", "cosyvoice-v2", "cosyvoice-v3-flash",
            "qwen-audio-3.0-asr-flash", "qwen-audio-3.0-asr-flash-filetrans",
            "qwen-audio-3.0-tts-flash", "qwen-audio-3.0-realtime-plus",
            // 3.1 整条线：默认模型走的就是这几个，任何两个族不得同时认领
            "qwen-audio-3.1-asr-flash", "qwen-audio-3.1-asr-flash-filetrans",
            "qwen-audio-3.1-tts-flash", "qwen-audio-3.1-tts-plus",
            "qwen-audio-3.1-realtime-plus", "qwen-audio-3.1-realtime-flash",
            "qwen-audio-3.1-live",                                 // Live 与 realtime 互斥，名字各归各面
            "qwen3-asr-flash-realtime", "qwen3-livetranslate-flash-realtime",
            "qwen3.5-omni-plus-realtime", "paraformer-v2",
        ];
        foreach (var m in models)
        {
            int claimed = new[]
            {
                ModelRouting.IsAsyncFileTransModel(m),
                ModelRouting.IsFlashFileTransModel(m),
                ModelRouting.IsCosyVoiceModel(m),
                ModelRouting.IsQwenAudioTtsModel(m),
                ModelRouting.IsQwenAudioRealtimeModel(m),
                ModelRouting.IsQwenAudioLiveModel(m),
                ModelRouting.IsQwenOmniRealtimeModel(m),
                ModelRouting.IsQwenAsrRealtimeModel(m),
                ModelRouting.IsQwenLiveTranslateRealtimeModel(m),
                ModelRouting.IsFunAsrRealtimeModel(m),
            }.Count(x => x);
            Assert.True(claimed <= 1, $"{m} 被 {claimed} 个族同时认领");
        }
    }
}
