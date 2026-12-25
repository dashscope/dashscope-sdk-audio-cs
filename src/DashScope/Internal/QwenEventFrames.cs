// Copyright (c) Alibaba, Inc. and its affiliates.
using System.Text.Json;
using System.Text.Json.Nodes;
using DashScope.Internal;

namespace DashScope.Internal;

/// <summary>OpenAI Realtime 风格事件帧组包（每帧独立 event_id = 32 位 UUID）。</summary>
internal static class QwenEventFrames
{
    public static string Simple(string type) => JsonBuilder.Build(w =>
    {
        w.WriteStartObject();
        WriteHead(w, type);
        w.WriteEndObject();
    });

    public static string Build(string type, Action<Utf8JsonWriter> writeBody) => JsonBuilder.Build(w =>
    {
        w.WriteStartObject();
        WriteHead(w, type);
        writeBody(w);
        w.WriteEndObject();
    });

    /// <summary>
    /// 从 <c>response.done</c> 的 response 对象里提取可读的异常收尾原因。
    /// 服务端在截断/失败时把线索放在 <c>status_details</c>（字符串或
    /// <c>{type,reason,message,error{code,message}}</c>）、<c>error</c> 或
    /// <c>incomplete_details.reason</c>，形态不固定，这里合并成一行文本供诊断。
    /// </summary>
    public static string? FailureReason(JsonNode? response)
    {
        var parts = new List<string>(4);
        void Add(string name, string? value)
        {
            if (!string.IsNullOrEmpty(value)) parts.Add($"{name}={value}");
        }

        var details = response.Prop("status_details");
        Add("status_details", details.AsString()); // 字符串形态
        Add("type", details.Prop("type").AsString());
        Add("reason", details.Prop("reason").AsString());
        Add("message", details.Prop("message").AsString());
        var inner = details.Prop("error");
        Add("error_code", inner.Prop("code").AsString());
        Add("error_message", inner.Prop("message").AsString());

        var error = response.Prop("error");
        Add("error_code", error.Prop("code").AsString());
        Add("error_message", error.Prop("message").AsString());

        Add("incomplete_reason", response.Prop("incomplete_details").Prop("reason").AsString());

        return parts.Count == 0 ? null : string.Join("; ", parts);
    }

    private static void WriteHead(Utf8JsonWriter w, string type)
    {
        w.WriteString("event_id", Guid.NewGuid().ToString("N"));
        w.WriteString("type", type);
    }
}
