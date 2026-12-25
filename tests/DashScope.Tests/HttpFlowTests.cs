// Copyright (c) Alibaba, Inc. and its affiliates.
using System.Text.Json.Nodes;
using DashScope;
using DashScope.Internal;
using DashScope.Transcription;

namespace DashScope.Tests;

/// <summary>用回环 HTTP 服务器驱动文件转写（异步两段式 / Flash 同步 / Flash SSE）的完整流程。</summary>
public class HttpFlowTests
{
    private const string Key = "sk-test";

    private const string SucceededQuery = """
    {
      "request_id": "req-query",
      "output": {
        "task_id": "t-1",
        "task_status": "SUCCEEDED",
        "submit_time": "2026-10-01 10:00:00.000",
        "end_time": "2026-10-01 10:00:20.000",
        "results": [
          {
            "file_url": "https://example.com/a.wav",
            "subtask_status": "SUCCEEDED",
            "transcription_url": "TRANSCRIPTION_URL"
          }
        ]
      },
      "usage": { "duration": 12 }
    }
    """;

    private const string TranscriptionFile = """
    {
      "file_url": "https://example.com/a.wav",
      "properties": { "audio_format": "pcm_s16le", "channels": [0], "original_sampling_rate": 16000,
                     "original_duration_in_milliseconds": 12000 },
      "transcripts": [
        {
          "channel_id": 0,
          "content_duration_in_milliseconds": 10000,
          "text": "今天天气不错。",
          "sentences": [
            { "sentence_id": 1, "begin_time": 760, "end_time": 3200, "text": "今天天气不错。", "speaker_id": 0 }
          ]
        }
      ]
    }
    """;

    [Fact]
    public async Task FileTrans_Submit_Poll_Poll_Download()
    {
        string? resultUrl = null;
        using var server = MiniHttpServer.Start((call, nth) => call.Method switch
        {
            "POST" when call.Path.EndsWith("/services/audio/asr/transcription")
                => (200, """{"request_id":"req-submit","output":{"task_id":"t-1","task_status":"PENDING"}}""", null),
            // 第 1 次轮询 RUNNING，第 2 次 SUCCEEDED（POST 是第 1 个请求）
            "GET" when call.Path.StartsWith("/api/v1/tasks/t-1")
                => (200, nth == 2
                    ? """{"output":{"task_id":"t-1","task_status":"RUNNING","results":[]}}"""
                    : SucceededQuery.Replace("TRANSCRIPTION_URL", resultUrl!), null),
            "GET" when call.Path.StartsWith("/dashscope/results/")
                => (200, TranscriptionFile, null),
            _ => (404, """{"code":"NotFound"}""", null),
        });
        resultUrl = $"{server.BaseUrl}/dashscope/results/1.json";

        using var client = new FunAsrFileTranscriber(new FileTranscriberOptions
        {
            ApiKey = Key,
            Url = $"{server.BaseUrl}/dashscope/api/v1/services/audio/asr/transcription",
            PollInterval = TimeSpan.FromMilliseconds(20),
            CompletionTimeout = TimeSpan.FromSeconds(20),
        });

        var seen = new List<FunAsrTaskStatus>();
        var outputs = await client.TranscribeAsync(
            new FileTranscriptionRequest
            {
                Model = "qwen-audio-3.1-asr-flash-filetrans",
                FileUrls = new List<string> { "https://example.com/a.wav" },
                KeepDialect = true,
                LanguageHints = new List<string> { "zh" },
            },
            new Progress<FileTranscriptionResult>(r => { lock (seen) seen.Add(r.TaskStatus); }));

        // 提交请求：Bearer（首字母大写）+ 异步头 + parameters 恒输出
        var submit = server.Calls[0];
        Assert.Equal("POST", submit.Method);
        Assert.Equal($"Bearer {Key}", submit.Headers["Authorization"]);
        Assert.Equal("enable", submit.Headers["X-DashScope-Async"]);
        Assert.Equal(DashScopeInfo.SdkClient, submit.Headers[DashScopeInfo.SdkClientHeader]);
        var submitBody = JsonNode.Parse(submit.Body)!;
        Assert.Equal("qwen-audio-3.1-asr-flash-filetrans", submitBody.At("model").AsString());
        Assert.True(submitBody.Has("parameters"));
        Assert.Equal(true, submitBody.At("parameters", "keep_dialect").AsBool());

        // 轮询：GET /api/v1/tasks/{id}，直到任务终结
        var polls = server.Calls.Where(c => c.Path.StartsWith("/api/v1/tasks/")).ToArray();
        Assert.Equal(2, polls.Length);
        Assert.Equal("GET", polls[0].Method);
        Assert.Equal($"Bearer {Key}", polls[0].Headers["Authorization"]);
        Assert.Equal(DashScopeInfo.SdkClient, polls[0].Headers[DashScopeInfo.SdkClientHeader]);
        Assert.Equal(2, seen.Count);
        Assert.Equal(FunAsrTaskStatus.Running, seen[0]);
        Assert.Equal(FunAsrTaskStatus.Succeeded, seen[1]);

        // 子任务信息 + 结果文件已下载解析
        var output = Assert.Single(outputs);
        Assert.Equal(FunAsrTaskStatus.Succeeded, output.Subtask.SubtaskStatus);
        Assert.Equal(resultUrl, output.Subtask.TranscriptionUrl);
        Assert.Equal("https://example.com/a.wav", output.Subtask.FileUrl);
        var channel = Assert.Single(output.Transcription.Transcripts);
        Assert.Equal("今天天气不错。", channel.Text);
        Assert.Equal(10000, channel.ContentDurationMs);
        Assert.Equal(0, Assert.Single(channel.Sentences).SpeakerId);
        Assert.Equal(16000, output.Transcription.Properties!.OriginalSamplingRate);
        Assert.Equal("/dashscope/results/1.json", server.Calls[^1].Path);

        // 下载结果是服务端给的存储地址（生产上是 OSS 预签名 URL），主机不属于百炼网关：
        // 绝不能把 API Key 发出去，但 SDK 身份头照发（不含机密）
        var download = server.Calls[^1];
        Assert.Equal("GET", download.Method);
        Assert.DoesNotContain("Authorization", download.Headers.Keys);
        // 一个 Key 都不该出现在下载请求的任何头里（比如误走 X-DashScope-* 透传）
        var downloadHeaders = string.Join("\n",
            download.Headers.Select(kv => string.Concat(kv.Key, ": ", kv.Value)));
        Assert.DoesNotContain(Key, downloadHeaders, StringComparison.Ordinal);
        Assert.Equal(DashScopeInfo.SdkClient, download.Headers[DashScopeInfo.SdkClientHeader]);
    }

    [Fact]
    public async Task FileTrans_FailedSubtask_ThrowsHttpServerError()
    {
        using var server = MiniHttpServer.Start((_, _) => (200, """
        {"output":{"task_id":"t-2","task_status":"SUCCEEDED","results":[
          {"file_url":"https://example.com/b.wav","subtask_status":"FAILED",
           "code":"FILE_DOWNLOAD_FAILED","message":"download failed"}]}}
        """, null));

        using var client = new FunAsrFileTranscriber(new FileTranscriberOptions
        {
            ApiKey = Key,
            Url = $"{server.BaseUrl}/dashscope/api/v1/services/audio/asr/transcription",
            PollInterval = TimeSpan.FromMilliseconds(10),
        });

        // 整体 SUCCEEDED 但子任务 FAILED：SDK 比 C++ 更严格，会报错
        var ex = await Assert.ThrowsAsync<DashScopeException>(() => client.TranscribeAsync(
            new FileTranscriptionRequest
            {
                Model = "fun-asr",
                FileUrls = new List<string> { "https://example.com/b.wav" },
            }));
        Assert.Equal(DashScopeErrorCode.HttpServerError, ex.Code);
        Assert.Contains("FILE_DOWNLOAD_FAILED", ex.Message);
    }

    [Fact]
    public async Task FileTrans_Http401_MapsToAuthFailed()
    {
        using var server = MiniHttpServer.Start((_, _) =>
            (401, """{"code":"InvalidApiKey","message":"Invalid API-key provided.","request_id":"r"}""", null));

        using var client = new FunAsrFileTranscriber(new FileTranscriberOptions
        {
            ApiKey = "sk-bad",
            Url = $"{server.BaseUrl}/dashscope/api/v1/services/audio/asr/transcription",
        });

        var ex = await Assert.ThrowsAsync<DashScopeException>(() => client.SubmitAsync(
            new FileTranscriptionRequest
            {
                Model = "fun-asr",
                FileUrls = new List<string> { "https://example.com/a.wav" },
            }));
        Assert.Equal(DashScopeErrorCode.AuthFailed, ex.Code);
        Assert.Equal("InvalidApiKey", ex.ServerErrorCode);
        Assert.Equal("r", ex.RequestId);
    }

    [Fact]
    public async Task FileTrans_UnrecognizedModel_StillSubmitsViaAsync()
    {
        // 复刻 C++ 的 default 分支：未识别的模型名不在正向判定里，但仍走异步两段式提交
        // （只有明确的 Flash 模型名会被本地拦下）。这里用 401 证明请求已到达 HTTP 层。
        using var server = MiniHttpServer.Start((_, _) =>
            (401, """{"code":"InvalidApiKey","message":"no such model"}""", null));

        using var client = new FunAsrFileTranscriber(new FileTranscriberOptions
        {
            ApiKey = Key,
            Url = $"{server.BaseUrl}/dashscope/api/v1/services/audio/asr/transcription",
        });

        var ex = await Assert.ThrowsAsync<DashScopeException>(() => client.SubmitAsync(
            new FileTranscriptionRequest
            {
                Model = "fun-asr-pro",
                FileUrls = new List<string> { "https://example.com/a.wav" },
            }));
        Assert.Equal(DashScopeErrorCode.AuthFailed, ex.Code);
        Assert.DoesNotContain("fun-asr-flash", server.Last.Body);
    }

    /// <summary>
    /// 实时识别的名字（qwen-audio-*-asr-flash-streaming / -message）在异步文件转写上会被
    /// 服务端回一句看不出所以然的 HTTP 400 url error（真机实测），所以本地先拦并说明该用哪个
    /// 客户端类。拦住的前提是请求根本没发出去。
    /// </summary>
    [Theory]
    [InlineData("qwen-audio-3.1-asr-flash-streaming")]
    [InlineData("qwen-audio-3.1-asr-flash-message")]
    [InlineData("fun-asr-realtime")]
    public async Task FileTrans_RealtimeAsrModel_RejectedLocallyWithoutRequest(string model)
    {
        using var server = MiniHttpServer.Start((_, _) =>
            (200, """{"request_id":"r","output":{"task_id":"t","task_status":"PENDING"}}""", null));

        using var client = new FunAsrFileTranscriber(new FileTranscriberOptions
        {
            ApiKey = Key,
            Url = $"{server.BaseUrl}/dashscope/api/v1/services/audio/asr/transcription",
        });

        var ex = await Assert.ThrowsAsync<DashScopeException>(() => client.SubmitAsync(
            new FileTranscriptionRequest
            {
                Model = model,
                FileUrls = new List<string> { "https://example.com/a.wav" },
            }));
        Assert.Equal(DashScopeErrorCode.IllegalParam, ex.Code);
        Assert.Contains("FunAsrSpeechTranscriber", ex.Message, StringComparison.Ordinal);
        Assert.Empty(server.Calls);
    }

    /// <summary>
    /// Flash 面的守卫文案要指对方向：实时识别的名字该换客户端类（FunAsrSpeechTranscriber），
    /// 而不是被劝去用异步文件转写（那条路服务端同样只回 url error / ModelNotFound）。
    /// </summary>
    [Fact]
    public async Task Flash_RealtimeAsrModel_GuardPointsToRealtimeClient()
    {
        using var server = MiniHttpServer.Start((_, _) => (200, "{}", null));
        using var flash = new FunAsrFlashFileTranscriber(new FlashFileTranscriberOptions
        {
            ApiKey = Key,
            Url = $"{server.BaseUrl}/dashscope/api/v1/services/aigc/multimodal-generation/generation",
        });

        var ex = await Assert.ThrowsAsync<DashScopeException>(() => flash.TranscribeAsync(
            new FlashTranscriptionRequest
            {
                Model = "qwen-audio-3.1-asr-flash-streaming",
                Audio = "https://example.com/a.wav",
            }));
        Assert.Equal(DashScopeErrorCode.IllegalParam, ex.Code);
        Assert.Contains("FunAsrSpeechTranscriber", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("FunAsrFileTranscriber", ex.Message, StringComparison.Ordinal);
        Assert.Empty(server.Calls);

        // 真正的未知名照旧提示改走异步两段式
        var ex2 = await Assert.ThrowsAsync<DashScopeException>(() => flash.TranscribeAsync(
            new FlashTranscriptionRequest { Model = "fun-asr-pro", Audio = "https://example.com/a.wav" }));
        Assert.Contains("FunAsrFileTranscriber", ex2.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FileTrans_Cancel_UsesPostToTasksCancel()    {
        using var server = MiniHttpServer.Start((_, _) =>
            (200, """{"request_id":"r","output":{"task_id":"t-3","task_status":"CANCELED"}}""", null));

        using var client = new FunAsrFileTranscriber(new FileTranscriberOptions
        {
            ApiKey = Key,
            Url = $"{server.BaseUrl}/dashscope/api/v1/services/audio/asr/transcription",
        });
        await client.CancelTaskAsync("t-3");

        var call = server.Last;
        Assert.Equal("POST", call.Method);
        Assert.Equal("/api/v1/tasks/t-3/cancel", call.Path);
    }

    [Fact]
    public async Task Flash_Sync_ReturnsFinalSentence()
    {
        using var server = MiniHttpServer.Start((_, _) => (200, """
        {
          "request_id": "req-flash",
          "output": {
            "text": "我现在进行音频测试。",
            "sentence": {
              "sentence_id": 1, "sentence_end": true, "begin_time": 0, "end_time": 3856,
              "text": "我现在进行音频测试。", "channel_id": 0,
              "words": [{ "begin_time": 0, "end_time": 300, "text": "我", "punctuation": "", "fixed": true }]
            }
          },
          "usage": { "duration": 4 }
        }
        """, null));

        using var flash = new FunAsrFlashFileTranscriber(new FlashFileTranscriberOptions
        {
            ApiKey = Key,
            Url = $"{server.BaseUrl}/dashscope/api/v1/services/aigc/multimodal-generation/generation",
        });

        var result = await flash.TranscribeAsync(new FlashTranscriptionRequest
        {
            Model = "qwen-audio-3.1-asr-flash",
            Audio = "https://example.com/a.wav",
            Format = "wav",
            SampleRate = 16000,
        });

        Assert.Equal("req-flash", result.RequestId);
        Assert.Equal("我现在进行音频测试。", result.Sentence.Text);
        Assert.True(result.Sentence.SentenceEnd);
        Assert.Equal(4, result.UsageDurationSeconds);
        Assert.Equal("我", Assert.Single(result.Sentence.Words).Text);

        var call = server.Last;
        Assert.Equal($"Bearer {Key}", call.Headers["Authorization"]);
        Assert.Equal("disable", call.Headers["X-DashScope-SSE"]);
        Assert.Equal(DashScopeInfo.SdkClient, call.Headers[DashScopeInfo.SdkClientHeader]);
        var body = JsonNode.Parse(call.Body)!;
        Assert.Equal("16000", body.At("parameters", "sample_rate").AsString()); // 协议为字符串
        Assert.Equal("https://example.com/a.wav",
            body.At("input", "messages").Arr()[0].At("content").Arr()[0]
                .At("input_audio", "data").AsString());
    }

    [Fact]
    public async Task Flash_MissingSentenceEnd_IsServerError()
    {
        using var server = MiniHttpServer.Start((_, _) => (200, """
        {"request_id":"req-2","output":{"sentence":{"sentence_id":1,"text":"半句","sentence_end":false}}}
        """, null));

        using var flash = new FunAsrFlashFileTranscriber(new FlashFileTranscriberOptions
        {
            ApiKey = Key,
            Url = $"{server.BaseUrl}/dashscope/api/v1/services/aigc/multimodal-generation/generation",
        });

        var ex = await Assert.ThrowsAsync<DashScopeException>(() => flash.TranscribeAsync(
            new FlashTranscriptionRequest
            {
                Model = "fun-asr-flash",
                Audio = "https://example.com/a.wav",
            }));
        Assert.Equal(DashScopeErrorCode.HttpServerError, ex.Code);
        Assert.Equal("req-2", ex.RequestId);
    }

    [Fact]
    public async Task Flash_SseStreaming_YieldsPartialThenFinal()
    {
        var frames = new[]
        {
            """{"request_id":"req-3","output":{"text":"我","sentence":{"sentence_id":1,"sentence_end":false,"begin_time":0,"text":"我"}}}""",
            """{"request_id":"req-3","output":{"text":"我现在进行音频测试","sentence":{"sentence_id":1,"sentence_end":false,"begin_time":0,"text":"我现在进行音频测试"}}}""",
            """{"request_id":"req-3","output":{"text":"我现在进行音频测试。","sentence":{"sentence_id":1,"sentence_end":true,"begin_time":0,"end_time":3856,"text":"我现在进行音频测试。"}},"usage":{"duration":4}}""",
        };
        var sse = string.Concat(frames.Select(f => $"id:{Guid.NewGuid()}\nevent:result\n:HTTP_STATUS/200\ndata:{f}\n\n"));

        using var server = MiniHttpServer.Start((_, _) => (200, sse, "text/event-stream"));

        using var flash = new FunAsrFlashFileTranscriber(new FlashFileTranscriberOptions
        {
            ApiKey = Key,
            Url = $"{server.BaseUrl}/dashscope/api/v1/services/aigc/multimodal-generation/generation",
        });

        var texts = new List<string>();
        bool lastEnded = false;
        await foreach (var r in flash.TranscribeStreamingAsync(new FlashTranscriptionRequest
        {
            Model = "qwen-audio-3.1-asr-flash",
            Audio = "https://example.com/a.wav",
        }))
        {
            texts.Add(r.Text);
            lastEnded = r.Sentence.SentenceEnd;
        }

        Assert.Equal(3, texts.Count);
        Assert.Equal("我", texts[0]);
        Assert.Equal("我现在进行音频测试。", texts[^1]);
        Assert.True(lastEnded);
        Assert.Equal("enable", server.Last.Headers["X-DashScope-SSE"]);
    }

    [Fact]
    public async Task Flash_SseErrorEvent_IsServerError()
    {
        var sse = "id:1\nevent:error\n:HTTP_STATUS/400\ndata:{\"code\":\"BadRequest\",\"message\":\"bad audio\"}\n\n";
        using var server = MiniHttpServer.Start((_, _) => (200, sse, "text/event-stream"));

        using var flash = new FunAsrFlashFileTranscriber(new FlashFileTranscriberOptions
        {
            ApiKey = Key,
            Url = $"{server.BaseUrl}/dashscope/api/v1/services/aigc/multimodal-generation/generation",
        });

        var ex = await Assert.ThrowsAsync<DashScopeException>(async () =>
        {
            await foreach (var _ in flash.TranscribeStreamingAsync(new FlashTranscriptionRequest
            {
                Model = "fun-asr-flash",
                Audio = "https://example.com/a.wav",
            }))
            {
            }
        });
        Assert.Equal(DashScopeErrorCode.HttpServerError, ex.Code);
        Assert.Equal("BadRequest", ex.ServerErrorCode);
    }

    [Fact]
    public async Task Flash_InvalidJson_IsResponseInvalid()
    {
        using var server = MiniHttpServer.Start((_, _) => (200, "<html>gateway error</html>", "text/html"));

        using var flash = new FunAsrFlashFileTranscriber(new FlashFileTranscriberOptions
        {
            ApiKey = Key,
            Url = $"{server.BaseUrl}/dashscope/api/v1/services/aigc/multimodal-generation/generation",
        });

        var ex = await Assert.ThrowsAsync<DashScopeException>(() => flash.TranscribeAsync(
            new FlashTranscriptionRequest { Model = "fun-asr-flash", Audio = "https://example.com/a.wav" }));
        Assert.Equal(DashScopeErrorCode.HttpResponseInvalid, ex.Code);
    }
}
