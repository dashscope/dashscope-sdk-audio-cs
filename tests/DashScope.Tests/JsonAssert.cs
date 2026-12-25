// Copyright (c) Alibaba, Inc. and its affiliates.
using System.Text.Json.Nodes;
using DashScope.Internal;

namespace DashScope.Tests;

/// <summary>测试用 JSON 路径取值（值读取复用 SDK 内部 JsonRead 的宽容扩展）。</summary>
internal static class JsonAssert
{
    public static JsonNode? At(this JsonNode? node, params string[] path)
    {
        var current = node;
        foreach (var name in path)
        {
            current = current.Prop(name);
        }
        return current;
    }

    /// <summary>按路径取数组节点，缺失时返回空数组（便于断言 Count/索引）。</summary>
    public static JsonArray Arr(this JsonNode? node, params string[] path)
        => node.At(path) as JsonArray ?? new JsonArray();

    public static string? Str(this JsonNode? node, params string[] path)
        => node.At(path).AsString();

    public static int? Num(this JsonNode? node, params string[] path)
        => node.At(path).AsInt();

    public static long? Long(this JsonNode? node, params string[] path)
        => node.At(path).AsLong();

    public static double? Real(this JsonNode? node, params string[] path)
        => node.At(path).AsDouble();

    public static bool? Bool(this JsonNode? node, params string[] path)
        => node.At(path).AsBool();

    /// <summary>对象是否含有该键（可区分「键缺失」与「值为显式 null」）。</summary>
    public static bool Has(this JsonNode? node, string name)
        => node is JsonObject o && o.ContainsKey(name);

    public static string[] Keys(this JsonNode? node)
        => node is JsonObject o
            ? o.Select(kv => kv.Key).ToArray()
            : Array.Empty<string>();
}
