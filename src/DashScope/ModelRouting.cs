// Copyright (c) Alibaba, Inc. and its affiliates.
namespace DashScope;

/// <summary>
/// Qwen Realtime 系列（WebSocket 单连接、OpenAI Realtime 风格协议）的收尾方式。
/// 服务端对各模型族支持的结束语义不同，这里集中区分，避免统一死等 <c>session.finished</c>。
/// </summary>
public enum QwenRealtimeFinishMode
{
    /// <summary>发送 <c>session.finish</c> 并等待 <c>session.finished</c>；服务端若以关连接代替回执，视为正常结束。</summary>
    FinishAndWait,

    /// <summary>发送 <c>session.finish</c> 后直接断开。服务端接受该帧但不回 <c>session.finished</c>。</summary>
    FinishWithoutWait,

    /// <summary>不发任何协议帧，直接断开。服务端会把 <c>session.finish</c> 判为 <c>Invalid value</c>。</summary>
    CloseOnly,
}

/// <summary>
/// 百炼模型名族判定与协议差异集中处。
/// 命名规则复刻 C++ SDK 的 IsModelMatchWithDate / IsQwenAudioModelMatch：
/// 模型名允许带日期后缀（<c>基名-仅数字与短横线</c>）；因 fun-asr / fun-asr-flash 互为前缀，
/// 不能用子串包含判断。<see cref="MatchQwenAudioVariant"/> 额外支持作品变体后缀
/// （如 <c>qwen-audio-3.0-realtime-plus</c> 归一为基名 <c>qwen-audio-3.0-realtime</c>）。
/// </summary>
/// <remarks>
/// 未在此清单中的模型名一律按「未知」处理：各客户端仍会把原名下发给服务端，
/// 因此新模型上线前也可用；本类只影响收尾协议等客户端侧行为。
/// </remarks>
public static class ModelRouting
{
    /// <summary>基名 + 可选日期后缀 精确匹配。例：fun-asr、fun-asr-2025-11-07 ✓；fun-asr-pro ✗。</summary>
    public static bool MatchWithDate(string model, string basis)
    {
        if (model == basis) return true;
        if (model.Length <= basis.Length + 1) return false;
        if (!model.StartsWith(basis, StringComparison.Ordinal)) return false;
        if (model[basis.Length] != '-') return false;
        for (int i = basis.Length + 1; i < model.Length; i++)
        {
            char c = model[i];
            if (c != '-' && !char.IsAsciiDigit(c)) return false;
        }
        return true;
    }

    /// <summary>
    /// qwen-audio 系列匹配：<c>qwen-audio-&lt;版本&gt;-&lt;suffix&gt;[-日期]</c>，
    /// 版本段为数字与点（如 3.0、3.5、4.0.1），且必须以数字结尾。
    /// </summary>
    public static bool MatchQwenAudio(string model, string suffix)
    {
        if (!TryQwenAudioBasis(model, out string basis)) return false;
        return MatchWithDate(model, basis + "-" + suffix);
    }

    /// <summary>
    /// qwen-audio 系列 + 作品变体：<c>qwen-audio-&lt;版本&gt;-&lt;suffix&gt;[-变体][-日期]</c>。
    /// 例：suffix=realtime 时 <c>qwen-audio-3.0-realtime</c>、<c>qwen-audio-3.0-realtime-plus</c> 均命中。
    /// </summary>
    public static bool MatchQwenAudioVariant(string model, string suffix)
    {
        if (MatchQwenAudio(model, suffix)) return true;
        if (!TryQwenAudioBasis(model, out string basis)) return false;

        string head = basis + "-" + suffix; // qwen-audio-3.0-realtime
        if (model.Length <= head.Length + 1) return false;
        if (!model.StartsWith(head + "-", StringComparison.Ordinal)) return false;

        // 变体段只允许字母、数字与短横线（日期尾巴同样落在此校验内）
        foreach (char c in model.AsSpan(head.Length + 1))
        {
            if (!char.IsAsciiLetterOrDigit(c) && c != '-') return false;
        }
        return true;
    }

    /// <summary>是否 <c>fun-asr-realtime</c>（含日期后缀）——实时听写模型。</summary>
    public static bool IsFunAsrRealtimeModel(string model)
        => MatchWithDate(model, "fun-asr-realtime");

    /// <summary>
    /// 是否走「实时语音识别」task 双工协议（<c>run-task</c> / <c>finish-task</c>）的听写模型：
    /// <c>fun-asr-realtime[-日期]</c>、<c>qwen-audio-&lt;版本&gt;-asr-flash-streaming</c> 与 <c>-message</c>。
    /// 真机实测：3.1 这两个名字只存在于这一面——异步文件转写提交报 <c>url error</c>、
    /// Flash 面按命名规则必然走错报文，所以它们归 <see cref="Speech.FunAsrSpeechTranscriber"/>，
    /// 不被文件转写的两个判定认领。差异只在结果形态：streaming 持续下发中间结果，
    /// message 默认只出定稿（显式 <c>IntermediateResultEnabled = true</c> 后才有中间结果）。
    /// </summary>
    public static bool IsRealtimeTranscriptionModel(string model)
        => IsFunAsrRealtimeModel(model)
           || MatchQwenAudio(model, "asr-flash-streaming")
           || MatchQwenAudio(model, "asr-flash-message");

    /// <summary>是否属于「异步两段式」文件转写模型（fun-asr / fun-asr-mtl / paraformer* / qwen-audio-*-asr-flash-filetrans）。
    /// 注意这里认的是<b>命名规则</b>，不等于服务端有货：fun-asr-mtl 已于 2026-10-10 下线
    /// （真机回 HTTP 404 Model not exist.），留着只是为了名字仍能被正确归类。</summary>
    public static bool IsAsyncFileTransModel(string model)
        => MatchQwenAudio(model, "asr-flash-filetrans")
           || MatchWithDate(model, "fun-asr")
           || MatchWithDate(model, "fun-asr-mtl");

    /// <summary>是否属于「Flash 单次同步」文件转写模型（fun-asr-flash / qwen-audio-*-asr-flash）。</summary>
    public static bool IsFlashFileTransModel(string model)
        => MatchQwenAudio(model, "asr-flash")
           || MatchWithDate(model, "fun-asr-flash");

    /// <summary>是否 CosyVoice 语音合成模型（<c>cosyvoice-v*</c>，走任务协议）。</summary>
    public static bool IsCosyVoiceModel(string model)
        => model.StartsWith("cosyvoice-", StringComparison.Ordinal);

    /// <summary>
    /// 是否 Sambert 语音合成模型（<c>sambert-*-v1</c>）。同一条百炼推理通道、同一个
    /// <c>run-task</c>，但方言不同：<c>header.streaming=out</c>，文本必须在 run-task 的
    /// <c>payload.input.text</c> 里一次性发完，没有 continue-task / finish-task，
    /// 报文里也没有 voice 参数（发音人就是模型名）。必须用
    /// <see cref="Speech.SambertSpeechSynthesizer"/> 调用；按 CosyVoice 的 duplex 方言
    /// 硬调会被服务端回 <c>InvalidParameter: Request text is invalid!</c>。
    /// </summary>
    public static bool IsSambertModel(string model)
        => model.StartsWith("sambert-", StringComparison.Ordinal)
           && model.EndsWith("-v1", StringComparison.Ordinal);

    /// <summary>是否 qwen-audio 语音合成模型（<c>qwen-audio-&lt;版本&gt;-tts[-变体]</c>，与 CosyVoice 同一任务协议）。</summary>
    public static bool IsQwenAudioTtsModel(string model)
        => MatchQwenAudioVariant(model, "tts");

    /// <summary>是否 qwen-audio 实时语音对话模型（<c>qwen-audio-&lt;版本&gt;-realtime[-变体]</c>）。</summary>
    public static bool IsQwenAudioRealtimeModel(string model)
        => MatchQwenAudioVariant(model, "realtime");

    /// <summary>
    /// 是否 qwen-audio 全双工语音会话模型（<c>qwen-audio-&lt;版本&gt;-live[-变体][-日期]</c>）。
    /// 与 <c>*-realtime</c> 同为 api-ws/v1/realtime 端点，但事件词汇是第三套方言
    /// （<c>session.input_audio.append</c> 上行 / <c>session.close</c> 收尾），
    /// 必须走 <see cref="Qwen.QwenLiveConversation"/>；两个面的名字互斥，SDK 本地双向拦截。
    /// </summary>
    public static bool IsQwenAudioLiveModel(string model)
        => MatchQwenAudioVariant(model, "live");

    /// <summary>是否 Qwen-Omni 实时全模态模型（qwen3-omni-flash-realtime、qwen3.5-omni-plus/flash-realtime、qwen-omni-turbo-*）。</summary>
    public static bool IsQwenOmniRealtimeModel(string model)
    {
        if (!model.StartsWith("qwen", StringComparison.Ordinal)) return false;
        if (!model.Contains("-omni-", StringComparison.Ordinal)) return false;
        return HasStage(model, "realtime") || HasStage(model, "latest");
    }

    /// <summary>是否 Qwen 实时语音识别模型（qwen3-asr-flash-realtime）。</summary>
    public static bool IsQwenAsrRealtimeModel(string model)
        => MatchWithDate(model, "qwen3-asr-flash-realtime")
           || (model.StartsWith("qwen", StringComparison.Ordinal)
               && model.Contains("-asr-", StringComparison.Ordinal) && HasStage(model, "realtime"));

    /// <summary>是否 Qwen 实时翻译模型（qwen3-livetranslate-flash-realtime、qwen3.5-livetranslate-flash-realtime）。</summary>
    public static bool IsQwenLiveTranslateRealtimeModel(string model)
        => MatchWithDate(model, "qwen3-livetranslate-flash-realtime")
           || MatchWithDate(model, "qwen3.5-livetranslate-flash-realtime")
           || (model.StartsWith("qwen", StringComparison.Ordinal)
               && model.Contains("-livetranslate-", StringComparison.Ordinal) && HasStage(model, "realtime"));

    /// <summary>是否本 SDK 已知的 Qwen Realtime 系列（单连接 JSON 协议）模型。</summary>
    public static bool IsKnownRealtimeModel(string model)
        => IsQwenAudioRealtimeModel(model)
           || IsQwenOmniRealtimeModel(model)
           || IsQwenAsrRealtimeModel(model)
           || IsQwenLiveTranslateRealtimeModel(model);

    /// <summary>
    /// 按模型名推断 Realtime 会话的收尾方式。
    /// 依据真机实测：qwen-audio-*-realtime 接受 <c>session.finish</c> 但不回 <c>session.finished</c>；
    /// qwen3.x omni-realtime 会把 <c>session.finish</c> 判为 <c>Invalid value</c>。
    /// 未知模型保守取 <see cref="QwenRealtimeFinishMode.FinishAndWait"/>（服务端关连接时仍按正常结束收敛）。
    /// </summary>
    public static QwenRealtimeFinishMode GetRealtimeFinishMode(string model)
    {
        if (IsQwenAudioRealtimeModel(model)) return QwenRealtimeFinishMode.FinishWithoutWait;
        if (IsQwenOmniRealtimeModel(model)) return QwenRealtimeFinishMode.CloseOnly;
        return QwenRealtimeFinishMode.FinishAndWait;
    }

    /// <summary>解析 <c>qwen-audio-&lt;版本&gt;</c> 基名（不含族后缀），版本段以数字结尾。</summary>
    private static bool TryQwenAudioBasis(string model, out string basis)
    {
        const string prefix = "qwen-audio-";
        basis = string.Empty;
        if (!model.StartsWith(prefix, StringComparison.Ordinal)) return false;

        int i = prefix.Length;
        bool lastWasDigit = false;
        while (i < model.Length)
        {
            char c = model[i];
            if (char.IsAsciiDigit(c))
            {
                lastWasDigit = true;
                i++;
            }
            else if (c == '.' && lastWasDigit
                     && i + 1 < model.Length && char.IsAsciiDigit(model[i + 1]))
            {
                lastWasDigit = false;
                i++;
            }
            else
            {
                break;
            }
        }

        // 版本段为空、不以数字结尾、或后面没有 '-' 都不是 qwen-audio 族
        if (i == prefix.Length || !lastWasDigit) return false;
        if (i >= model.Length || model[i] != '-') return false;

        basis = prefix + model[prefix.Length..i];
        return true;
    }

    /// <summary>模型名是否以 <paramref name="stage"/> 作为最后一个连字符段（可再带尾巴）。</summary>
    private static bool HasStage(string model, string stage)
    {
        string head = "-" + stage;
        int k = model.IndexOf(head, StringComparison.Ordinal);
        while (k >= 0)
        {
            int end = k + head.Length;
            if (end == model.Length || model[end] == '-') return true;
            k = model.IndexOf(head, end, StringComparison.Ordinal);
        }
        return false;
    }
}
