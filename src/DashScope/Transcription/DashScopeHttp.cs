// Copyright (c) Alibaba, Inc. and its affiliates.
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DashScope.Internal;

namespace DashScope.Transcription;

/// <summary>共享的百炼 HTTP 客户端辅助（错误映射、请求构造）。</summary>
internal sealed class DashScopeHttp : IDisposable
{
    public HttpClient Client { get; }

    public DashScopeHttp(TimeSpan timeout)
    {
        Client = new HttpClient(new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        })
        {
            Timeout = timeout,
        };
    }

    /// <summary>
    /// 构造百炼网关请求。所有请求都带 SDK 身份头；Authorization 只在 <paramref name="apiKey"/>
    /// 非空时发送。
    /// </summary>
    /// <param name="method">HTTP 方法。</param>
    /// <param name="url">目标地址。</param>
    /// <param name="apiKey">
    /// 鉴权 Key；<b>null 表示不发 Authorization 头</b>。下载服务端给出的
    /// <c>transcription_url</c>（OSS 预签名地址）时必须走这条路，否则 Key 会被发给第三方存储域。
    /// </param>
    /// <param name="workspaceId">业务空间 ID，可选。</param>
    public HttpRequestMessage NewRequest(HttpMethod method, Uri url, string? apiKey, string? workspaceId)
    {
        var request = new HttpRequestMessage(method, url);
        if (!string.IsNullOrEmpty(apiKey))
        {
            request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + apiKey);
        }
        if (!string.IsNullOrEmpty(workspaceId))
        {
            request.Headers.TryAddWithoutValidation("X-DashScope-WorkSpace", workspaceId);
        }
        request.Headers.TryAddWithoutValidation("user-agent", DashScopeInfo.UserAgent);
        // 网关按 x-dashscope 前缀透传给后端服务，SDK 版本由此可在服务端侧统计
        request.Headers.TryAddWithoutValidation(DashScopeInfo.SdkClientHeader, DashScopeInfo.SdkClient);
        return request;
    }

    /// <summary>发送并读完整响应体；HTTP 非 2xx 抛 <see cref="DashScopeException"/>。</summary>
    public async Task<string> SendAsStringAsync(
        HttpRequestMessage request, CancellationToken ct, string? context = null)
    {
        HttpResponseMessage response;
        try
        {
            response = await Client.SendAsync(request, ct).ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            throw new DashScopeException(
                DashScopeErrorCode.HttpSendFailed,
                $"HTTP 请求失败{Suffix(context)}: {ex.Message}", innerException: ex);
        }
        catch (TaskCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new DashScopeException(
                DashScopeErrorCode.ConnectionTimeout,
                $"HTTP 请求超时{Suffix(context)}", innerException: ex);
        }

        using (response)
        {
            string body;
            try
            {
                body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                throw new DashScopeException(
                    DashScopeErrorCode.HttpReceiveFailed,
                    $"读取 HTTP 响应失败{Suffix(context)}: {ex.Message}", innerException: ex);
            }

            if (!response.IsSuccessStatusCode)
            {
                throw FromHttp((int)response.StatusCode, body, context);
            }
            return body;
        }
    }

    public static DashScopeException FromHttp(int statusCode, string body, string? context)
    {
        string? code = null;
        string? message = null;
        string? requestId = null;
        try
        {
            var node = JsonNode.Parse(body) as JsonObject;
            code = node.Prop("code").AsString();
            message = node.Prop("message").AsString();
            requestId = node.Prop("request_id").AsString();
        }
        catch
        {
            // 非 JSON 错误体
        }
        message ??= body.Length > 256 ? body[..256] : body;
        return new DashScopeException(
            statusCode == 401 || statusCode == 403
                ? DashScopeErrorCode.AuthFailed
                : DashScopeErrorCode.HttpServerError,
            $"HTTP {statusCode}{Suffix(context)}: {message}",
            serverErrorCode: code,
            serverErrorMessage: message,
            requestId: requestId);
    }

    private static string Suffix(string? context) => context is null ? string.Empty : $"（{context}）";

    public static StringContent JsonContent(string json)
    {
        var content = new StringContent(json, Encoding.UTF8, "application/json");
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        return content;
    }

    public static JsonNode? ParseJson(string body)
    {
        try
        {
            return JsonNode.Parse(body);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static DashScopeException InvalidResponse(string what, string body)
        => new(DashScopeErrorCode.HttpResponseInvalid,
            $"{what}: 响应不是合法 JSON 或缺少必需字段。原文: {body[..Math.Min(256, body.Length)]}");

    public void Dispose() => Client.Dispose();
}
