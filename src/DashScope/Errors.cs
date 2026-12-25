// Copyright (c) Alibaba, Inc. and its affiliates.
namespace DashScope;

/// <summary>
/// SDK 错误码。与 C++ NUI SDK 的 240xxx 段保持一致的取值语义，
/// 并补充了少量本地（客户端侧）错误码。
/// </summary>
public static class DashScopeErrorCode
{
    /// <summary>成功。</summary>
    public const int Success = 0;
    /// <summary>配置无效。</summary>
    public const int ConfigInvalid = 240001;
    /// <summary>参数非法。</summary>
    public const int IllegalParam = 240002;
    /// <summary>当前状态不允许该调用。</summary>
    public const int StateInvalid = 240014;
    /// <summary>音频推送过快。</summary>
    public const int UpdateAudioError = 240051;
    /// <summary>网络错误。</summary>
    public const int NetworkError = 240062;
    /// <summary>Socket 被关闭。</summary>
    public const int SocketClosed = 240069;
    /// <summary>鉴权失败（API Key 无效或未开通模型权限）。</summary>
    public const int AuthFailed = 240070;
    /// <summary>HTTP 发送失败。</summary>
    public const int HttpSendFailed = 240072;
    /// <summary>HTTP 响应体为空。</summary>
    public const int HttpReceiveFailed = 240073;
    /// <summary>HTTP 响应非法（不是合法 JSON 或缺少必需字段）。</summary>
    public const int HttpResponseInvalid = 240074;
    /// <summary>服务端返回错误（task_status=FAILED、缺少 output 等）。</summary>
    public const int HttpServerError = 240075;
    /// <summary>百炼服务端错误（task-failed，需以 header.error_code / error_message 为准）。</summary>
    public const int ServerError = 240080;
    /// <summary>连接超时。</summary>
    public const int ConnectionTimeout = 240091;
    /// <summary>等待 task-started / session.created 超时。</summary>
    public const int StartTimeout = 240092;
    /// <summary>等待 task-finished / session.finished 超时。</summary>
    public const int StopTimeout = 240093;
}

/// <summary>DashScope SDK 统一异常。</summary>
public class DashScopeException : Exception
{
    public DashScopeException(
        int code,
        string message,
        string? serverErrorCode = null,
        string? serverErrorMessage = null,
        string? taskId = null,
        string? requestId = null,
        Exception? innerException = null)
        : base(BuildMessage(message, serverErrorCode), innerException)
    {
        Code = code;
        ServerErrorCode = serverErrorCode;
        ServerErrorMessage = serverErrorMessage;
        TaskId = taskId;
        RequestId = requestId;
    }

    /// <summary>SDK 错误码，见 <see cref="DashScopeErrorCode"/>。</summary>
    public int Code { get; }

    /// <summary>服务端字符串错误码（如 <c>InvalidParameter</c>），仅服务端报错时有值。</summary>
    public string? ServerErrorCode { get; }

    /// <summary>服务端错误描述。</summary>
    public string? ServerErrorMessage { get; }

    /// <summary>关联的任务 ID / 会话 ID，便于向服务端排障。</summary>
    public string? TaskId { get; }

    /// <summary>关联的 request_id，便于向服务端排障。</summary>
    public string? RequestId { get; }

    private static string BuildMessage(string message, string? serverErrorCode)
        => serverErrorCode is null ? message : $"{message} (server_error_code={serverErrorCode})";
}

/// <summary>异步事件（识别/合成/会话）错误回调参数。</summary>
public sealed class DashScopeErrorEventArgs : EventArgs
{
    /// <summary>SDK 错误码。</summary>
    public required int Code { get; init; }

    /// <summary>服务端字符串错误码（如 InvalidParameter），可能为 null。</summary>
    public string? ServerErrorCode { get; init; }

    /// <summary>错误描述。</summary>
    public string? ServerErrorMessage { get; init; }

    /// <summary>任务 ID / 会话 ID。</summary>
    public string? TaskId { get; init; }

    /// <summary>原始异常（网络异常等）。</summary>
    public Exception? InnerException { get; init; }

    public override string ToString()
        => $"[Code={Code} ServerCode={ServerErrorCode ?? "-"} TaskId={TaskId ?? "-"}] {ServerErrorMessage ?? Message}";

    private string Message => ServerErrorMessage ?? base.ToString() ?? "DashScope 错误。";
}
