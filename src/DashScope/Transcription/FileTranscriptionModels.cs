// Copyright (c) Alibaba, Inc. and its affiliates.
using System.Text.Json.Nodes;

namespace DashScope.Transcription;

/// <summary>任务状态（output.task_status / subtask_status）。</summary>
public enum FunAsrTaskStatus
{
    /// <summary>排队中。</summary>
    Pending,
    /// <summary>处理中。</summary>
    Running,
    /// <summary>成功。</summary>
    Succeeded,
    /// <summary>失败。</summary>
    Failed,
    /// <summary>任务不存在或状态未知。</summary>
    Unknown,
    /// <summary>已取消（列表接口）。</summary>
    Canceled,
}

internal static class FunAsrTaskStatusParser
{
    public static FunAsrTaskStatus Parse(string? status) => status switch
    {
        "PENDING" => FunAsrTaskStatus.Pending,
        "RUNNING" => FunAsrTaskStatus.Running,
        "SUCCEEDED" => FunAsrTaskStatus.Succeeded,
        "FAILED" => FunAsrTaskStatus.Failed,
        "CANCELED" or "CANCELLED" => FunAsrTaskStatus.Canceled,
        _ => FunAsrTaskStatus.Unknown,
    };
}

/// <summary>上下文增强消息（普通 Fun-ASR 的 input.context 条目）。结构原样透传。</summary>
public sealed class ContextMessage
{
    /// <summary>直接给定 JSON 对象文本（role/content 结构由调用方按协议组装）。</summary>
    public required string Json { get; init; }
}

/// <summary>Fun-ASR 异步文件转写任务请求。</summary>
public sealed class FileTranscriptionRequest
{
    /// <summary>
    /// 模型名，默认 <c>qwen-audio-3.1-asr-flash-filetrans</c>；真机验证还可用
    /// <c>qwen-audio-3.0-asr-flash-filetrans</c>、<c>fun-asr</c>、<c>paraformer-v2</c>、
    /// <c>paraformer-8k-v2</c>（8kHz 电话录音）。<c>fun-asr-mtl</c> 已下线，服务端回
    /// Model not exist.，不要再用。
    /// </summary>
    public string Model { get; set; } = "qwen-audio-3.1-asr-flash-filetrans";

    /// <summary>待转写音频的公网 HTTP/HTTPS URL 列表（不支持 oss://；官方单次可多文件，SDK 建议一次 1 个）。</summary>
    public IList<string> FileUrls { get; set; } = new List<string>();

    /// <summary>预编译热词表 ID。</summary>
    public string? VocabularyId { get; set; }

    /// <summary>即时热词（词 → 权重 1~5，50=超级热词）。</summary>
    public IDictionary<string, int>? Vocabulary { get; set; }

    /// <summary>要识别的声道索引（从 0 起）。每条音轨独立计费，null 按 [0] 下发。</summary>
    public IList<int>? ChannelId { get; set; }

    /// <summary>敏感词过滤配置（字符串形态的内嵌 JSON，原样下发）。</summary>
    public string? SpecialWordFilter { get; set; }

    /// <summary>说话人分离（仅单声道有效；结果每句带 speaker_id；建议音频 ≤2h）。</summary>
    public bool? DiarizationEnabled { get; set; }

    /// <summary>说话人数量提示（2~100），仅 DiarizationEnabled=true 生效；&lt;2 不下发。</summary>
    public int? SpeakerCount { get; set; }

    /// <summary>语种提示；Fun-ASR 系列仅第一个生效。</summary>
    public IList<string>? LanguageHints { get; set; }

    /// <summary>方言保留。</summary>
    public bool? KeepDialect { get; set; }

    /// <summary>上下文增强消息列表（input_text/text 各最多 5 条，每轮 ≤400 字符）。</summary>
    public IList<ContextMessage>? Context { get; set; }

    /// <summary>逃生通道：JSON 对象文本，属性平铺合并进 parameters。</summary>
    public string? ExtraParametersJson { get; set; }
}

/// <summary>提交任务返回。</summary>
public sealed class FileTranscriptionSubmission
{
    public required string RequestId { get; init; }

    /// <summary>异步任务 ID（24 小时有效）。</summary>
    public required string TaskId { get; init; }

    public FunAsrTaskStatus TaskStatus { get; init; }

    /// <summary>提交响应原文。</summary>
    public JsonObject? Raw { get; init; }
}

/// <summary>单个音频文件的子任务结果。</summary>
public sealed class FileTranscriptionSubtask
{
    public string FileUrl { get; init; } = string.Empty;

    public FunAsrTaskStatus SubtaskStatus { get; init; }

    /// <summary>识别结果 JSON 文件链接（24 小时有效），成功时有值。</summary>
    public string? TranscriptionUrl { get; init; }

    /// <summary>子任务错误码（如 FILE_DOWNLOAD_FAILED），失败时有值。</summary>
    public string? Code { get; init; }

    public string? Message { get; init; }
}

/// <summary>查询任务返回。</summary>
public sealed class FileTranscriptionResult
{
    public string? RequestId { get; init; }

    public required string TaskId { get; init; }

    public FunAsrTaskStatus TaskStatus { get; init; }

    /// <summary>整体任务失败时的错误码/信息（output.code / output.message）。</summary>
    public string? Code { get; init; }

    public string? Message { get; init; }

    public string? SubmitTime { get; init; }

    public string? ScheduledTime { get; init; }

    public string? EndTime { get; init; }

    /// <summary>用量（秒），usage.duration。</summary>
    public long? UsageDurationSeconds { get; init; }

    /// <summary>每个音频文件一条。注意：多子任务时整体 SUCCEEDED 不代表每个子任务成功，须看 SubtaskStatus。</summary>
    public IReadOnlyList<FileTranscriptionSubtask> Results { get; init; } =
        Array.Empty<FileTranscriptionSubtask>();

    /// <summary>查询响应原文。</summary>
    public JsonObject? Raw { get; init; }

    /// <summary>任务是否已终结（SUCCEEDED / FAILED）。</summary>
    public bool IsTerminal =>
        TaskStatus is FunAsrTaskStatus.Succeeded or FunAsrTaskStatus.Failed
            or FunAsrTaskStatus.Canceled;
}

/// <summary>转写结果 JSON 文件（transcription_url 下载内容）。</summary>
public sealed class TranscriptionFile
{
    public string FileUrl { get; init; } = string.Empty;

    public TranscriptionAudioProperties? Properties { get; init; }

    public IReadOnlyList<TranscriptChannel> Transcripts { get; init; } =
        Array.Empty<TranscriptChannel>();

    /// <summary>结果文件原文。</summary>
    public JsonObject? Raw { get; init; }
}

/// <summary>源音频属性。</summary>
public sealed class TranscriptionAudioProperties
{
    /// <summary>如 pcm_s16le。</summary>
    public string? AudioFormat { get; init; }

    public IReadOnlyList<int> Channels { get; init; } = Array.Empty<int>();

    public int? OriginalSamplingRate { get; init; }

    public long? OriginalDurationMs { get; init; }
}

/// <summary>一条音轨的转写结果。</summary>
public sealed class TranscriptChannel
{
    /// <summary>音轨索引（与请求 channel_id 对应）。</summary>
    public int ChannelId { get; init; }

    /// <summary>被判定为语音内容的时长（毫秒），计费依据。</summary>
    public long ContentDurationMs { get; init; }

    /// <summary>整轨拼接文本。</summary>
    public string Text { get; init; } = string.Empty;

    public IReadOnlyList<TranscriptSentence> Sentences { get; init; } =
        Array.Empty<TranscriptSentence>();
}

/// <summary>句级结果。</summary>
public sealed class TranscriptSentence
{
    public long BeginTimeMs { get; init; }

    public long EndTimeMs { get; init; }

    public string Text { get; init; } = string.Empty;

    public int SentenceId { get; init; }

    /// <summary>说话人索引（从 0 起），仅开启 diarization 时有值。</summary>
    public int? SpeakerId { get; init; }

    public IReadOnlyList<TranscriptWord> Words { get; init; } = Array.Empty<TranscriptWord>();
}

/// <summary>词级时间戳。</summary>
public sealed class TranscriptWord
{
    public long BeginTimeMs { get; init; }

    public long EndTimeMs { get; init; }

    /// <summary>词文本（英文词可能带尾随空格）。</summary>
    public string Text { get; init; } = string.Empty;

    /// <summary>词后标点，无标点为空串。</summary>
    public string Punctuation { get; init; } = string.Empty;
}

/// <summary>子任务 + 已下载解析的转写结果文件。</summary>
public sealed record FileTranscriptionOutput(
    FileTranscriptionSubtask Subtask,
    TranscriptionFile Transcription);
