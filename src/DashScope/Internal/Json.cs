// Copyright (c) Alibaba, Inc. and its affiliates.
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace DashScope.Internal;

/// <summary>SDK 版本、客户端标识与 User-Agent 信息。</summary>
internal static class DashScopeInfo
{
    /// <summary>版本取自程序集元数据（csproj 的 <c>&lt;Version&gt;</c>），避免与包版本两处维护。</summary>
    public static readonly string Version = ResolveVersion();

    /// <summary>
    /// 客户端标识请求头。新网关按 <c>x-dashscope</c> 前缀原样透传给后端服务，
    /// 用于按 SDK 与版本维度统计、排障，取值须与各语言 SDK 同形：
    /// <c>java-sdk/2.23.0/audio</c>、<c>python-sdk/1.27.6/audio</c>。
    /// </summary>
    public const string SdkClientHeader = "x-dashscope-sdk-client";

    /// <summary>本 SDK 的客户端标识：<c>&lt;语言&gt;-sdk/&lt;版本&gt;/&lt;模态&gt;</c>，本 SDK 只做音频。</summary>
    public static string SdkClient => $"csharp-sdk/{Version}/audio";

    /// <summary>运行平台（按实际判定，不硬编码宿主类型）。</summary>
    private static string Platform =>
        OperatingSystem.IsMacOS() ? "macos"
        : OperatingSystem.IsWindows() ? "windows"
        : OperatingSystem.IsLinux() ? "linux"
        : "unknown";

    public static readonly string UserAgent =
        $"dashscope/nui-csharp;version/{Version};platform/{Platform}" +
        $";framework/net{Environment.Version.Major};arch/{RuntimeInformation.OSArchitecture}";

    private static string ResolveVersion()
    {
        var info = typeof(DashScopeInfo).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (string.IsNullOrEmpty(info)) return "0.0.0";
        int plus = info.IndexOf('+', StringComparison.Ordinal); // 源链接会在版本后追加 commit
        return plus < 0 ? info : info[..plus];
    }
}

/// <summary>API Key 解析（显式参数 → 环境变量 DASHSCOPE_API_KEY）。</summary>
internal static class DashScopeAuth
{
    public const string EnvApiKeyVariable = "DASHSCOPE_API_KEY";

    public static string ResolveApiKey(string? apiKey)
    {
        var key = string.IsNullOrWhiteSpace(apiKey)
            ? Environment.GetEnvironmentVariable(EnvApiKeyVariable)
            : apiKey;
        if (string.IsNullOrWhiteSpace(key))
        {
            throw new DashScopeException(
                DashScopeErrorCode.IllegalParam,
                $"未提供 API Key：请设置 Options.ApiKey，或配置环境变量 {EnvApiKeyVariable}。");
        }
        return key.Trim();
    }

    /// <summary>本 SDK 只实现百炼（DashScope）协议；老 NLS 网关地址一律拒绝。</summary>
    public static void EnsureDashScopeUrl(string url)
    {
        if (!url.Contains("dashscope", StringComparison.OrdinalIgnoreCase)
            && !url.Contains("maas", StringComparison.OrdinalIgnoreCase))
        {
            throw new DashScopeException(
                DashScopeErrorCode.ConfigInvalid,
                "本 SDK 仅支持百炼(DashScope)协议，不支持老 NLS 网关。url 需为 dashscope.aliyuncs.com 或 {WorkspaceId}.{region}.maas.aliyuncs.com 形式。");
        }
    }
}

/// <summary>上行 JSON 报文构造工具（System.Text.Json Utf8JsonWriter 封装）。</summary>
internal static class JsonBuilder
{
    /// <summary>构造一段紧凑 JSON 文本。</summary>
    public static string Build(Action<Utf8JsonWriter> write)
    {
        var ms = new MemoryStream(512);
        using (var w = new Utf8JsonWriter(ms))
        {
            write(w);
            w.Flush();
        }
        return Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
    }

    /// <summary>非 null 才写字符串字段。</summary>
    public static void Str(Utf8JsonWriter w, string name, string? value)
    {
        if (value is not null) w.WriteString(name, value);
    }

    /// <summary>非 null 才写整数字段。</summary>
    public static void Num(Utf8JsonWriter w, string name, long? value)
    {
        if (value.HasValue) w.WriteNumber(name, value.Value);
    }

    /// <summary>非 null 才写浮点字段。</summary>
    public static void Real(Utf8JsonWriter w, string name, double? value)
    {
        if (value.HasValue) w.WriteNumber(name, value.Value);
    }

    /// <summary>非 null 才写布尔字段。</summary>
    public static void Bool(Utf8JsonWriter w, string name, bool? value)
    {
        if (value.HasValue) w.WriteBoolean(name, value.Value);
    }

    /// <summary>非空集合才写字符串数组字段。</summary>
    public static void StrArray(Utf8JsonWriter w, string name, IList<string>? values)
    {
        if (values is null || values.Count == 0) return;
        w.WriteStartArray(name);
        foreach (var s in values) w.WriteStringValue(s);
        w.WriteEndArray();
    }

    /// <summary>非空集合才写整数数组字段。</summary>
    public static void NumArray(Utf8JsonWriter w, string name, IList<int>? values)
    {
        if (values is null || values.Count == 0) return;
        w.WriteStartArray(name);
        foreach (var v in values) w.WriteNumberValue(v);
        w.WriteEndArray();
    }

    /// <summary>非空字典才写“词 → 整数权重”对象（即时热词）。</summary>
    public static void WeightMap(Utf8JsonWriter w, string name, IDictionary<string, int>? values)
    {
        if (values is null || values.Count == 0) return;
        w.WriteStartObject(name);
        foreach (var kv in values) w.WriteNumber(kv.Key, kv.Value);
        w.WriteEndObject();
    }

    /// <summary>非空才写原始 JSON 片段（对象/数组透传，需为合法 JSON）。</summary>
    public static void Raw(Utf8JsonWriter w, string name, string? rawJson)
    {
        if (string.IsNullOrWhiteSpace(rawJson)) return;
        w.WritePropertyName(name);
        w.WriteRawValue(rawJson);
    }

    /// <summary>写显式 null 字段（用于 <c>turn_detection: null</c> 这类协议三态）。</summary>
    public static void ExplicitNull(Utf8JsonWriter w, string name)
    {
        w.WriteNull(name);
    }

    /// <summary>把一个 JSON 对象的所有属性平铺合并进当前对象（extra 逃生通道）。</summary>
    public static void MergeRawObject(Utf8JsonWriter w, string? rawJsonObject)
    {
        if (string.IsNullOrWhiteSpace(rawJsonObject)) return;
        JsonNode? node;
        try
        {
            node = JsonNode.Parse(rawJsonObject);
        }
        catch (JsonException)
        {
            return; // 非法 JSON 直接忽略
        }
        if (node is not JsonObject obj) return;
        foreach (var kv in obj)
        {
            w.WritePropertyName(kv.Key);
            if (kv.Value is null) w.WriteNullValue();
            else w.WriteRawValue(kv.Value.ToJsonString());
        }
    }
}

/// <summary>下行 JSON 报文宽松读取工具：类型不符时返回 null 而不是抛异常。</summary>
internal static class JsonRead
{
    /// <summary>安全取属性（不存在/非对象返回 null）。</summary>
    public static JsonNode? Prop(this JsonNode? node, string name)
        => node is JsonObject o && o.TryGetPropertyValue(name, out var v) ? v : null;

    public static string? AsString(this JsonNode? node)
    {
        if (node is not JsonValue v) return null;
        try
        {
            if (v.TryGetValue(out string? s)) return s;
            if (v.TryGetValue(out int i)) return i.ToString();
            if (v.TryGetValue(out long l)) return l.ToString();
        }
        catch (InvalidOperationException) { }
        return null;
    }

    public static long? AsLong(this JsonNode? node)
    {
        if (node is not JsonValue v) return null;
        try
        {
            if (v.TryGetValue(out long l)) return l;
            if (v.TryGetValue(out int i)) return i;
            if (v.TryGetValue(out double d)) return (long)d;
        }
        catch (InvalidOperationException) { }
        return null;
    }

    public static int? AsInt(this JsonNode? node)
    {
        var l = node.AsLong();
        return l.HasValue ? (int)l.Value : null;
    }

    public static double? AsDouble(this JsonNode? node)
    {
        if (node is not JsonValue v) return null;
        try
        {
            if (v.TryGetValue(out double d)) return d;
            if (v.TryGetValue(out int i)) return i;
            if (v.TryGetValue(out long l)) return l;
        }
        catch (InvalidOperationException) { }
        return null;
    }

    public static bool? AsBool(this JsonNode? node)
    {
        if (node is not JsonValue v) return null;
        try
        {
            if (v.TryGetValue(out bool b)) return b;
        }
        catch (InvalidOperationException) { }
        return null;
    }

    /// <summary>把子树复制为独立的 JsonObject（供事件参数安全持有）。</summary>
    public static JsonObject? CloneObject(this JsonNode? node)
        => node is JsonObject o ? JsonNode.Parse(o.ToJsonString())!.AsObject() : null;
}
