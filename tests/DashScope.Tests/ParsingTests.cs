// Copyright (c) Alibaba, Inc. and its affiliates.
using System.Text.Json.Nodes;
using DashScope.Internal;
using DashScope.Speech;
using DashScope.Transcription;

namespace DashScope.Tests;

/// <summary>下行报文解析（样例取自 docs/dash_*_cpp_sdk.md 的真实报文形态）。</summary>
public class ParsingTests
{
    // ---------------- 实时识别 result-generated ----------------

    [Fact]
    public void RecognitionSentence_EndFrame_WithWordsAndStash()
    {
        var output = JsonNode.Parse("""
        {
          "sentence": {
            "sentence_id": 1,
            "begin_time": 1805,
            "end_time": 3856,
            "text": "我现在进行Linux环境的音频测试。",
            "sentence_begin": false,
            "sentence_end": true,
            "channel_id": 0,
            "words": [
              { "begin_time": 1805, "end_time": 2105, "text": "我", "punctuation": "", "fixed": true },
              { "begin_time": 2105, "end_time": 2405, "text": "现在", "punctuation": "", "fixed": false },
              { "begin_time": 3556, "end_time": 3856, "text": "测试", "punctuation": "。", "fixed": true }
            ],
            "stash": { "sentence_id": 2, "text": "下面是下一句的预览" }
          },
          "output": { "sentence": { "text": "服务端冗余的同名嵌套节点，应被忽略" } },
          "request_id": "req-2f3a"
        }
        """);

        var s = RecognitionSentence.Parse(output)!;
        Assert.Equal(1, s.SentenceId);
        Assert.Equal(1805, s.BeginTimeMs);
        Assert.Equal(3856, s.EndTimeMs);
        Assert.True(s.IsEnd);
        Assert.False(s.IsBegin);
        Assert.Equal("我现在进行Linux环境的音频测试。", s.Text);
        Assert.Equal("req-2f3a", s.RequestId);
        Assert.Equal("下面是下一句的预览", s.StashText);

        Assert.Equal(3, s.Words.Count);
        Assert.Equal("现在", s.Words[1].Text);
        Assert.Equal(false, s.Words[1].Fixed);
        Assert.Equal("。", s.Words[2].Punctuation);
        Assert.Equal(3856, s.Words[2].EndTimeMs);
    }

    [Fact]
    public void RecognitionSentence_BeginAndIntermediateFrames()
    {
        var begin = RecognitionSentence.Parse(JsonNode.Parse("""
        { "sentence": { "sentence_id": 2, "begin_time": 4000, "text": "",
                        "sentence_begin": true, "sentence_end": false } }
        """))!;
        Assert.True(begin.IsBegin);
        Assert.False(begin.IsEnd);
        Assert.Equal(string.Empty, begin.Text);
        Assert.Empty(begin.Words);
        Assert.Null(begin.EndTimeMs);

        var partial = RecognitionSentence.Parse(JsonNode.Parse("""
        { "sentence": { "sentence_id": 2, "begin_time": 4000, "text": "正在识别",
                        "sentence_begin": false, "sentence_end": false } }
        """))!;
        Assert.False(partial.IsBegin);
        Assert.False(partial.IsEnd);
    }

    [Fact]
    public void RecognitionSentence_FallsBackToOutputText_AndIgnoresNullFrames()
    {
        // 少数模型只在 output.text 给文本
        var only = RecognitionSentence.Parse(JsonNode.Parse("""{ "text": "只有整段文本" }"""))!;
        Assert.Equal("只有整段文本", only.Text);

        Assert.Null(RecognitionSentence.Parse(JsonNode.Parse("""{ "usage": { "duration": 3 } }""")));
        Assert.Null(RecognitionSentence.Parse(null));
    }

    [Fact]
    public void RecognitionSentence_SpeakerId()
    {
        var s = RecognitionSentence.Parse(JsonNode.Parse("""
        { "sentence": { "text": "你好", "sentence_end": true, "speaker_id": "1" } }
        """))!;
        Assert.Equal("1", s.SpeakerId);
    }

    // ---------------- 异步文件转写：查询响应 ----------------

    [Fact]
    public void FileTrans_ParseQueryResponse_SucceededWithMixedSubtasks()
    {
        const string body = """
        {
          "request_id": "req-1",
          "output": {
            "task_id": "task-abc",
            "task_status": "SUCCEEDED",
            "submit_time": "2026-10-01 10:00:00.000",
            "scheduled_time": "2026-10-01 10:00:01.000",
            "end_time": "2026-10-01 10:00:20.000",
            "results": [
              {
                "file_url": "https://example.com/a.wav",
                "finish_reason": "SUCCESS",
                "subtask_status": "SUCCEEDED",
                "transcription_url": "https://dashscope-result.oss-cn-beijing.aliyuncs.com/1.json"
              },
              {
                "file_url": "https://example.com/b.wav",
                "subtask_status": "FAILED",
                "code": "FILE_DOWNLOAD_FAILED",
                "message": "file not found"
              }
            ]
          },
          "usage": { "duration": 123 }
        }
        """;

        var r = FunAsrFileTranscriber.ParseQueryResponse(body, "fallback-id");
        Assert.Equal("task-abc", r.TaskId);
        Assert.Equal("req-1", r.RequestId);
        Assert.Equal(FunAsrTaskStatus.Succeeded, r.TaskStatus);
        Assert.True(r.IsTerminal);
        Assert.Equal(123, r.UsageDurationSeconds);
        Assert.Equal(2, r.Results.Count);
        Assert.Equal(FunAsrTaskStatus.Succeeded, r.Results[0].SubtaskStatus);
        Assert.Equal("https://dashscope-result.oss-cn-beijing.aliyuncs.com/1.json",
            r.Results[0].TranscriptionUrl);
        Assert.Equal(FunAsrTaskStatus.Failed, r.Results[1].SubtaskStatus);
        Assert.Equal("FILE_DOWNLOAD_FAILED", r.Results[1].Code);
        Assert.Equal("file not found", r.Results[1].Message);
        Assert.Null(r.Results[0].Code);
    }

    [Fact]
    public void FileTrans_ParseQueryResponse_RunningAndFailed()
    {
        var running = FunAsrFileTranscriber.ParseQueryResponse("""
        {"output":{"task_id":"t2","task_status":"RUNNING","results":[
          {"file_url":"https://example.com/a.wav","subtask_status":"PENDING"}]}}
        """, "t2");
        Assert.Equal(FunAsrTaskStatus.Running, running.TaskStatus);
        Assert.False(running.IsTerminal);
        Assert.Equal(FunAsrTaskStatus.Pending, running.Results[0].SubtaskStatus);

        // 整体失败：output.code / output.message
        var failed = FunAsrFileTranscriber.ParseQueryResponse("""
        {"output":{"task_id":"t3","task_status":"FAILED","code":"InvalidFile","message":"音频无法解码"}}
        """, "t3");
        Assert.Equal(FunAsrTaskStatus.Failed, failed.TaskStatus);
        Assert.Equal("InvalidFile", failed.Code);
        Assert.Equal("音频无法解码", failed.Message);

        // task_id 缺失时回退到调用方给定值；未知状态 → Unknown
        var odd = FunAsrFileTranscriber.ParseQueryResponse(
            """{"output":{"task_status":"QUEUED_X"}}""", "t4");
        Assert.Equal("t4", odd.TaskId);
        Assert.Equal(FunAsrTaskStatus.Unknown, odd.TaskStatus);

        var ex = Assert.Throws<DashScopeException>(() => FunAsrFileTranscriber.ParseQueryResponse(
            """{"code":"Throttling","message":"too many"}""", "t5"));
        Assert.Equal(DashScopeErrorCode.HttpServerError, ex.Code);
    }

    // ---------------- 异步文件转写：结果文件 ----------------

    [Fact]
    public void FileTrans_ParseTranscriptionFile()
    {
        var node = JsonNode.Parse("""
        {
          "file_url": "https://example.com/a.wav",
          "properties": {
            "audio_format": "pcm_s16le",
            "channels": [0, 1],
            "original_sampling_rate": 16000,
            "original_duration_in_milliseconds": 120000
          },
          "transcripts": [
            {
              "channel_id": 0,
              "content_duration_in_milliseconds": 98000,
              "text": "第一句。第二句。",
              "sentences": [
                {
                  "sentence_id": 1, "begin_time": 760, "end_time": 3200,
                  "text": "第一句。", "speaker_id": 0,
                  "words": [
                    { "begin_time": 760, "end_time": 1400, "text": "第一", "punctuation": "" },
                    { "begin_time": 1400, "end_time": 3200, "text": "句", "punctuation": "。" }
                  ]
                },
                { "sentence_id": 2, "begin_time": 3200, "end_time": 5200, "text": "第二句。" }
              ]
            }
          ]
        }
        """)!;

        var file = FunAsrFileTranscriber.ParseTranscriptionFile(node);
        Assert.Equal("https://example.com/a.wav", file.FileUrl);
        Assert.Equal("pcm_s16le", file.Properties!.AudioFormat);
        Assert.Equal(new[] { 0, 1 }, file.Properties.Channels.ToArray());
        Assert.Equal(16000, file.Properties.OriginalSamplingRate);
        Assert.Equal(120000, file.Properties.OriginalDurationMs);

        var channel = Assert.Single(file.Transcripts);
        Assert.Equal(0, channel.ChannelId);
        Assert.Equal(98000, channel.ContentDurationMs);
        Assert.Equal(2, channel.Sentences.Count);
        Assert.Equal(0, channel.Sentences[0].SpeakerId);
        Assert.Empty(channel.Sentences[1].Words);
        Assert.Equal("。", channel.Sentences[0].Words[1].Punctuation);
    }

    // ---------------- Flash 结果 ----------------

    [Fact]
    public void Flash_ParseSentence()
    {
        var sentence = JsonNode.Parse("""
        {
          "sentence_id": 1,
          "sentence_end": true,
          "begin_time": 0,
          "end_time": 5200,
          "text": "我现在进行Linux环境的音频测试。",
          "channel_id": 0,
          "words": [
            { "begin_time": 0, "end_time": 300, "text": "我", "punctuation": "", "fixed": false },
            { "begin_time": 4900, "end_time": 5200, "text": "测试", "punctuation": "。", "fixed": true }
          ]
        }
        """);

        var s = FlashSentence.Parse(sentence);
        Assert.Equal(1, s.SentenceId);
        Assert.True(s.SentenceEnd);
        Assert.Equal(5200, s.EndTimeMs);
        Assert.Equal(2, s.Words.Count);
        Assert.Equal(false, s.Words[0].Fixed);
        Assert.Equal(300, s.Words[0].EndTimeMs);
        Assert.Equal("。", s.Words[1].Punctuation);
    }

    // ---------------- Flash 音频入参三形态 ----------------

    [Fact]
    public async Task Flash_ResolveAudioData_UrlAndDataUriPassthrough()
    {
        const string url = "https://example.com/a.wav";
        Assert.Equal(url, await FunAsrFlashFileTranscriber.ResolveAudioDataAsync(
            new FlashTranscriptionRequest { Model = "fun-asr-flash", Audio = url }, default));

        const string dataUri = "data:audio/wav;base64,U2lHQQ==";
        Assert.Equal(dataUri, await FunAsrFlashFileTranscriber.ResolveAudioDataAsync(
            new FlashTranscriptionRequest { Model = "fun-asr-flash", Audio = dataUri }, default));

        // 既不是 URL 也不是本地文件：与 C++ 一致原样下发，由服务端报错
        Assert.Equal("/no/such/file.wav", await FunAsrFlashFileTranscriber.ResolveAudioDataAsync(
            new FlashTranscriptionRequest { Model = "fun-asr-flash", Audio = "/no/such/file.wav" },
            default));
    }

    [Fact]
    public async Task Flash_ResolveAudioData_LocalFileBecomesDataUri()
    {
        var path = Path.Combine(
            Path.GetTempPath(), "dashscope_cs_tests", $"sample_{Guid.NewGuid():N}.wav");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var bytes = new byte[] { 0x52, 0x49, 0x46, 0x46, 0x01, 0x02 };
        await File.WriteAllBytesAsync(path, bytes);
        try
        {
            var data = await FunAsrFlashFileTranscriber.ResolveAudioDataAsync(
                new FlashTranscriptionRequest
                {
                    Model = "qwen-audio-3.1-asr-flash",
                    Audio = path,
                    Format = "wav",
                },
                default);

            Assert.StartsWith("data:audio/wav;base64,", data);
            Assert.Equal(Convert.ToBase64String(bytes), data["data:audio/wav;base64,".Length..]);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task Flash_BodyUsesResolvedLocalFileDataUri()
    {
        var data = "data:audio/mp3;base64,AAAA";
        var body = JsonNode.Parse(FunAsrFlashFileTranscriber.BuildBody(
            new FlashTranscriptionRequest
            {
                Model = "qwen-audio-3.1-asr-flash",
                Audio = "/tmp/x.mp3",
                Format = "mp3",
            },
            data))!;

        Assert.Equal(data, body.At("input", "messages").Arr()[0]
            .At("content").Arr()[0].At("input_audio", "data").AsString());
    }
}

/// <summary>
/// response.done 异常收尾原因的提取。服务端把线索放在 status_details（字符串或对象）、
/// error 或 incomplete_details，形态不固定，这里逐种覆盖。
/// </summary>
public class QwenFailureReasonTests
{
    private static string? Reason(string responseJson)
        => QwenEventFrames.FailureReason(JsonNode.Parse(responseJson));

    [Theory]
    [InlineData("{}", null)]
    [InlineData("{\"status\":\"completed\"}", null)]
    [InlineData("{\"status\":\"failed\",\"status_details\":\"engine crash\"}", "status_details=engine crash")]
    [InlineData("{\"status\":\"failed\",\"status_details\":{\"type\":\"server_closed\"}}", "type=server_closed")]
    [InlineData("{\"status\":\"failed\",\"status_details\":{\"type\":\"busy\",\"error\":{\"code\":\"411\",\"message\":\"boom\"}}}",
                "type=busy; error_code=411; error_message=boom")]
    [InlineData("{\"status\":\"incomplete\",\"error\":{\"code\":\"c1\",\"message\":\"m1\"}}", "error_code=c1; error_message=m1")]
    [InlineData("{\"status\":\"incomplete\",\"incomplete_details\":{\"reason\":\"max_output\"}}", "incomplete_reason=max_output")]
    public void Extracts(string json, string? expected) => Assert.Equal(expected, Reason(json));
}
