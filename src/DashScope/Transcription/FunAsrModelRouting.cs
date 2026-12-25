// Copyright (c) Alibaba, Inc. and its affiliates.
namespace DashScope.Transcription;

/// <summary>
/// 百炼录音文件转写模型名路由判定。
/// 规则实现已集中到 <see cref="ModelRouting"/>（含实时对话、语音合成等族），
/// 本类保留文件转写相关的判定入口，语义与 C++ SDK 的
/// IsModelMatchWithDate / IsQwenAudioModelMatch 一致。
/// </summary>
public static class FunAsrModelRouting
{
    /// <summary>基名 + 可选日期后缀 精确匹配。例：fun-asr、fun-asr-2025-11-07 ✓；fun-asr-pro ✗。</summary>
    public static bool MatchWithDate(string model, string basis) => ModelRouting.MatchWithDate(model, basis);

    /// <summary>
    /// qwen-audio 系列匹配：<c>qwen-audio-&lt;版本&gt;-&lt;suffix&gt;[-日期]</c>，
    /// 版本段为数字与点（如 3.0、3.5、4.0.1），且必须以数字结尾。
    /// </summary>
    public static bool MatchQwenAudio(string model, string suffix) => ModelRouting.MatchQwenAudio(model, suffix);

    /// <summary>是否属于「异步两段式」文件转写模型（fun-asr / fun-asr-mtl / paraformer* / qwen-audio-*-asr-flash-filetrans）。</summary>
    public static bool IsAsyncFileTransModel(string model) => ModelRouting.IsAsyncFileTransModel(model);

    /// <summary>是否属于「Flash 单次同步」文件转写模型（fun-asr-flash / qwen-audio-*-asr-flash）。</summary>
    public static bool IsFlashFileTransModel(string model) => ModelRouting.IsFlashFileTransModel(model);
}
