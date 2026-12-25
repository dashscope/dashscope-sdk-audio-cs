// Copyright (c) Alibaba, Inc. and its affiliates.
using System.Text;
using System.Text.Json.Nodes;
using DashScope;
using DashScope.Internal;
using DashScope.Qwen;
using DashScope.Speech;

namespace DashScope.Tests;

/// <summary>服务端下行帧样例（run-task 双工协议 / Realtime 事件协议）。</summary>
internal static class DashFrames
{
    public static string TaskStarted(string taskId) =>
        "{\"header\":{\"event\":\"task-started\",\"task_id\":\"" + taskId + "\"},\"payload\":{}}";

    public static string ResultGenerated(string taskId, string payloadJson) =>
        "{\"header\":{\"event\":\"result-generated\",\"task_id\":\"" + taskId +
        "\"},\"payload\":" + payloadJson + "}";

    public static string TaskFinished(string taskId, string payloadJson = "{}") =>
        "{\"header\":{\"event\":\"task-finished\",\"task_id\":\"" + taskId +
        "\"},\"payload\":" + payloadJson + "}";

    public static string TaskFailed(string taskId, string code, string message) =>
        "{\"header\":{\"event\":\"task-failed\",\"task_id\":\"" + taskId +
        "\",\"error_code\":\"" + code + "\",\"error_message\":\"" + message + "\"},\"payload\":{}}";
}

/// <summary>用回环 WebSocket 服务器驱动 SDK 的完整协议时序（离线，无外网）。</summary>
public class ProtocolFlowTests
{
    private const string Key = "sk-test";

    private static string WsUrl(int port, string path) => $"ws://127.0.0.1:{port}{path}";

    [Fact]
    public async Task Asr_FullSequence_HeadersRunTaskAudioEventsFinish()
    {
        using var server = MiniWebSocketServer.Start();
        var accept = server.AcceptAsync();
        await using var asr = new FunAsrSpeechTranscriber(new FunAsrTranscriberOptions
        {
            ApiKey = Key,
            Url = WsUrl(server.Port, "/dashscope/api-ws/v1/inference"),
            Model = "fun-asr-realtime",
            Format = "pcm",
            SampleRate = 16000,
            MaxSentenceSilence = 800,
            Vocabulary = new Dictionary<string, int> { ["百炼"] = 5 },
        });

        var order = new List<string>();
        RecognitionSentence? final = null;
        float? completedDuration = null;
        asr.TranscriberStarted += (_, _) => order.Add("started");
        asr.SentenceBegin += (_, _) => order.Add("begin");
        asr.PartialResult += (_, _) => order.Add("partial");
        asr.SentenceEnd += (_, e) => { order.Add("end"); final = e.Sentence; };
        asr.Completed += (_, e) => { order.Add("completed"); completedDuration = e.UsageDurationSeconds; };
        asr.Failed += (_, _) => order.Add("failed");

        // 建连 + run-task
        var startTask = asr.StartAsync();
        await accept;
        Assert.Equal($"bearer {Key}", server.HandshakeHeaders["Authorization"]); // 小写 bearer
        Assert.Equal(DashScopeInfo.SdkClient, server.HandshakeHeaders[DashScopeInfo.SdkClientHeader]);
        Assert.Equal("/dashscope/api-ws/v1/inference", server.HandshakeTarget);

        var runTask = JsonNode.Parse(await server.ReceiveTextAsync())!;
        Assert.Equal("run-task", runTask.At("header", "action").AsString());
        Assert.Equal("duplex", runTask.At("header", "streaming").AsString());
        var taskId = runTask.At("header", "task_id").AsString()!;
        Assert.Equal(32, taskId.Length);
        Assert.Equal(asr.TaskId, taskId);
        Assert.Equal("recognition", runTask.At("payload", "function").AsString());
        Assert.Equal(800, runTask.At("payload", "parameters", "max_sentence_silence").AsInt());

        await server.SendTextAsync(DashFrames.TaskStarted(taskId));
        await startTask;

        // 未收到 task-started 之前不应放行：此处已放行，可送音频
        await asr.SendAudioAsync(new byte[] { 0x01, 0x02, 0x03, 0x04 });
        var (kind, audio) = await server.ReceiveFrameAsync();
        Assert.Equal(FrameKind.Binary, kind);
        Assert.Equal(new byte[] { 0x01, 0x02, 0x03, 0x04 }, audio);

        // 一句完整识别：句首 → 中间 → 句尾
        await server.SendTextAsync(DashFrames.ResultGenerated(taskId,
            """{"output":{"sentence":{"sentence_id":1,"begin_time":0,"text":"","sentence_begin":true}}}"""));
        await server.SendTextAsync(DashFrames.ResultGenerated(taskId,
            """{"output":{"sentence":{"sentence_id":1,"begin_time":0,"text":"我现在进行"}}}"""));
        await server.SendTextAsync(DashFrames.ResultGenerated(taskId,
            """{"output":{"sentence":{"sentence_id":1,"begin_time":0,"end_time":2400,"text":"我现在进行音频测试。","sentence_end":true},"usage":{"duration":3}}}"""));
        await Wait.UntilAsync(() => final is not null);

        // finish-task → task-finished
        var stopTask = asr.StopAsync();
        var finish = JsonNode.Parse(await server.ReceiveTextAsync())!;
        Assert.Equal("finish-task", finish.At("header", "action").AsString());
        Assert.Equal(taskId, finish.At("header", "task_id").AsString());
        Assert.True(finish.At("payload", "input") is JsonObject); // 收尾帧 payload.input 恒存在
        Assert.False(finish.At("payload", "input").Has("directive"));

        await server.SendTextAsync(DashFrames.TaskFinished(taskId, """{"usage":{"duration":3.5}}"""));
        await stopTask;

        Assert.Equal(new[] { "started", "begin", "partial", "end", "completed" }, order.ToArray());
        Assert.Equal("我现在进行音频测试。", final!.Text);
        Assert.Equal(2400, final.EndTimeMs);
        Assert.Equal(3.5f, completedDuration);
    }

    [Fact]
    public async Task Asr_TaskFailed_FailsStartWithServerError()
    {
        using var server = MiniWebSocketServer.Start();
        var accept = server.AcceptAsync();
        await using var asr = new FunAsrSpeechTranscriber(new FunAsrTranscriberOptions
        {
            ApiKey = Key,
            Url = WsUrl(server.Port, "/dashscope/api-ws/v1/inference"),
            Model = "fun-asr-realtime",
            WorkspaceId = "ws-1234",
        });
        DashScopeErrorEventArgs? fault = null;
        asr.Failed += (_, e) => fault = e;

        var startTask = asr.StartAsync();
        await accept;
        Assert.Equal("ws-1234", server.HandshakeHeaders["X-DashScope-WorkSpace"]);
        var taskId = JsonNode.Parse(await server.ReceiveTextAsync())!
            .At("header", "task_id").AsString()!;

        await server.SendTextAsync(DashFrames.TaskFailed(taskId, "InvalidParameter", "model not found"));

        var ex = await Assert.ThrowsAsync<DashScopeException>(() => startTask);
        Assert.Equal(DashScopeErrorCode.ServerError, ex.Code);           // 240080
        Assert.Equal("InvalidParameter", ex.ServerErrorCode);
        await Wait.UntilAsync(() => fault is not null);
        Assert.Equal("model not found", fault!.ServerErrorMessage);
    }

    [Fact]
    public async Task Asr_StartTimeout_UsesConfiguredMilliseconds()
    {
        using var server = MiniWebSocketServer.Start();
        var accept = server.AcceptAsync();
        await using var asr = new FunAsrSpeechTranscriber(new FunAsrTranscriberOptions
        {
            ApiKey = Key,
            Url = WsUrl(server.Port, "/dashscope/api-ws/v1/inference"),
            StartTimeout = TimeSpan.FromMilliseconds(300), // 真毫秒语义（C++ 会当秒等）
        });

        var startTask = asr.StartAsync();
        await accept;
        await server.ReceiveTextAsync(); // 服务端不回 task-started
        var ex = await Assert.ThrowsAsync<DashScopeException>(() => startTask);
        Assert.Equal(DashScopeErrorCode.StartTimeout, ex.Code); // 240092
    }

    // ---------------- StopAsync / CancelAsync 的排列组合 ----------------
    // 起因是业务问「调了 Stop 再调 Cancel 会怎样」。真机上跑过全部排列，两处缺陷钉在这里：
    // 一是 Cancel 抢先把等待位写成「连接被服务端关闭」，本端取消看起来像服务端故障；
    // 二是重复 Stop 会二次触发 Completed/SynthesisCompleted，拿终态事件做计数就翻倍。

    /// <summary>建连 → run-task → task-started，返回 task_id。</summary>
    private static async Task<string> StartAsrAsync(
        MiniWebSocketServer server, Task accept, FunAsrSpeechTranscriber asr)
    {
        var startTask = asr.StartAsync();
        await accept;
        var runTask = JsonNode.Parse(await server.ReceiveTextAsync())!;
        var taskId = runTask.At("header", "task_id").AsString()!;
        await server.SendTextAsync(DashFrames.TaskStarted(taskId));
        await startTask;
        return taskId;
    }

    /// <summary>同上，合成线。</summary>
    private static async Task<string> StartTtsAsync(
        MiniWebSocketServer server, Task accept, CosyVoiceSpeechSynthesizer tts)
    {
        var startTask = tts.StartAsync();
        await accept;
        var runTask = JsonNode.Parse(await server.ReceiveTextAsync())!;
        var taskId = runTask.At("header", "task_id").AsString()!;
        await server.SendTextAsync(DashFrames.TaskStarted(taskId));
        await startTask;
        return taskId;
    }

    private static FunAsrSpeechTranscriber NewAsr(int port) => new(new FunAsrTranscriberOptions
    {
        ApiKey = Key,
        Url = WsUrl(port, "/dashscope/api-ws/v1/inference"),
    });

    private static CosyVoiceSpeechSynthesizer NewTts(int port) => new(new CosyVoiceSynthesizerOptions
    {
        ApiKey = Key,
        Url = WsUrl(port, "/dashscope/api-ws/v1/inference"),
    });

    [Fact]
    public async Task Asr_CancelWhileStopPending_ReportsCancelNotServerClose()
    {
        using var server = MiniWebSocketServer.Start();
        var accept = server.AcceptAsync();
        await using var asr = NewAsr(server.Port);
        int failed = 0;
        asr.Failed += (_, _) => failed++;
        _ = await StartAsrAsync(server, accept, asr);

        // finish-task 已发出、task-finished 一直不来，此时从别处 Cancel
        var stopTask = asr.StopAsync();
        await server.ReceiveTextAsync(); // finish-task
        await asr.CancelAsync();

        var ex = await Assert.ThrowsAsync<DashScopeException>(() => stopTask);
        Assert.Equal(DashScopeErrorCode.SocketClosed, ex.Code); // 240069
        Assert.Contains("任务已取消", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("服务端关闭", ex.Message, StringComparison.Ordinal);
        Assert.Equal(0, failed); // 本端主动取消不该再补一条 Failed
    }

    [Fact]
    public async Task Asr_StopTwice_CompletedFiresExactlyOnce()
    {
        using var server = MiniWebSocketServer.Start();
        var accept = server.AcceptAsync();
        await using var asr = NewAsr(server.Port);
        int completed = 0;
        asr.Completed += (_, _) => completed++;
        var taskId = await StartAsrAsync(server, accept, asr);

        var stopTask = asr.StopAsync();
        await server.ReceiveTextAsync(); // finish-task
        await server.SendTextAsync(DashFrames.TaskFinished(taskId, """{"usage":{"duration":2}}"""));
        await stopTask;
        Assert.Equal(1, completed);

        // 第二次收尾：不发第二帧 finish-task，终态事件也不重放
        await asr.StopAsync();
        Assert.Equal(1, completed);
        Assert.Equal(1, server.ReceivedTexts.Count(t => t.Contains("finish-task", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Asr_CancelAfterStop_IsIdempotentAndSilent()
    {
        using var server = MiniWebSocketServer.Start();
        var accept = server.AcceptAsync();
        await using var asr = NewAsr(server.Port);
        int failed = 0;
        asr.Failed += (_, _) => failed++;
        var taskId = await StartAsrAsync(server, accept, asr);

        var stopTask = asr.StopAsync();
        await server.ReceiveTextAsync();
        await server.SendTextAsync(DashFrames.TaskFinished(taskId));
        await stopTask;

        // 客户最关心的一条：正常收尾之后再 Cancel，不抛、不多事件
        await asr.CancelAsync();
        await asr.CancelAsync();
        Assert.Equal(0, failed);
        await asr.DisposeAsync(); // 重复释放也安全
    }

    [Fact]
    public async Task Asr_CancelWithoutStop_NoFaultEventAndSendAudioRejected()
    {
        using var server = MiniWebSocketServer.Start();
        var accept = server.AcceptAsync();
        await using var asr = NewAsr(server.Port);
        int failed = 0, completed = 0;
        asr.Failed += (_, _) => failed++;
        asr.Completed += (_, _) => completed++;
        await StartAsrAsync(server, accept, asr);

        await asr.CancelAsync();
        Assert.Equal(0, failed);   // 主动放弃不该报服务端断连
        Assert.Equal(0, completed); // 收尾没走完不该有终态
        var ex = await Assert.ThrowsAsync<DashScopeException>(
            () => asr.SendAudioAsync(new byte[640]));
        Assert.Equal(DashScopeErrorCode.StateInvalid, ex.Code); // 240014
    }

    [Fact]
    public async Task Tts_CancelWhileStopPending_ReportsCancelNotServerClose()
    {
        using var server = MiniWebSocketServer.Start();
        var accept = server.AcceptAsync();
        await using var tts = NewTts(server.Port);
        int failed = 0;
        tts.Failed += (_, _) => failed++;
        await StartTtsAsync(server, accept, tts);

        var stopTask = tts.StopAsync();
        await server.ReceiveTextAsync(); // finish-task
        await tts.CancelAsync();

        var ex = await Assert.ThrowsAsync<DashScopeException>(() => stopTask);
        Assert.Equal(DashScopeErrorCode.SocketClosed, ex.Code);
        Assert.Contains("任务已取消", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("服务端关闭", ex.Message, StringComparison.Ordinal);
        Assert.Equal(0, failed);
    }

    [Fact]
    public async Task Tts_StopTwice_SynthesisCompletedFiresExactlyOnce()
    {
        using var server = MiniWebSocketServer.Start();
        var accept = server.AcceptAsync();
        await using var tts = NewTts(server.Port);
        int completed = 0;
        tts.SynthesisCompleted += (_, _) => completed++;
        var taskId = await StartTtsAsync(server, accept, tts);

        var stopTask = tts.StopAsync();
        await server.ReceiveTextAsync();
        await server.SendTextAsync(DashFrames.TaskFinished(taskId));
        await stopTask;
        Assert.Equal(1, completed);

        await tts.StopAsync();
        // 协议层的「取消本段但保留连接」也走同一次 task-finished，同样不许重放终态
        await tts.CancelSynthesisKeepConnectionAsync();
        Assert.Equal(1, completed);
        Assert.Equal(1, server.ReceivedTexts.Count(t => t.Contains("finish-task", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Asr_DisposeWithoutStop_BlamesClientNotServer()
    {
        using var server = MiniWebSocketServer.Start();
        var accept = server.AcceptAsync();
        var asr = NewAsr(server.Port);
        var msgs = new List<string>();
        int code = -1;
        asr.Failed += (_, e) => { code = e.Code; msgs.Add(e.ServerErrorMessage ?? ""); };
        await StartAsrAsync(server, accept, asr);

        // 没收尾就释放：仍然要有 Failed（任务确实中断了），但文案不能赖给服务端
        await asr.DisposeAsync();
        await Wait.UntilAsync(() => msgs.Count > 0);
        Assert.Equal(DashScopeErrorCode.SocketClosed, code); // 240069
        Assert.Contains("本端", msgs[0], StringComparison.Ordinal);
        Assert.DoesNotContain("服务端关闭", msgs[0], StringComparison.Ordinal);
    }

    [Fact]
    public async Task Asr_ServerCloseFrame_ReportsServerClose()
    {
        using var server = MiniWebSocketServer.Start();
        var accept = server.AcceptAsync();
        await using var asr = NewAsr(server.Port);
        var msgs = new List<string>();
        int code = -1;
        asr.Failed += (_, e) => { code = e.Code; msgs.Add(e.ServerErrorMessage ?? ""); };
        await StartAsrAsync(server, accept, asr);

        // 对端发正常关闭帧 → 必须仍然是「服务端关闭」，本端区分不许一刀切
        await server.SendCloseFrameAsync();
        await Wait.UntilAsync(() => msgs.Count > 0);
        Assert.Equal(DashScopeErrorCode.SocketClosed, code); // 240069
        Assert.Contains("服务端关闭", msgs[0], StringComparison.Ordinal);
        Assert.DoesNotContain("本端", msgs[0], StringComparison.Ordinal);
    }

    [Fact]
    public async Task Asr_AbruptRemoteClose_ReportsNetworkErrorNotLocalClose()
    {
        using var server = MiniWebSocketServer.Start();
        var accept = server.AcceptAsync();
        await using var asr = NewAsr(server.Port);
        var msgs = new List<string>();
        int code = -1;
        asr.Failed += (_, e) => { code = e.Code; msgs.Add(e.ServerErrorMessage ?? ""); };
        await StartAsrAsync(server, accept, asr);

        // 没有关闭帧的硬断：走「异常中断」那一路，同样不该被说成本端
        server.CloseConnection();
        await Wait.UntilAsync(() => msgs.Count > 0);
        Assert.Equal(DashScopeErrorCode.NetworkError, code); // 240062
        Assert.DoesNotContain("本端", msgs[0], StringComparison.Ordinal);

        // 连接已经死了之后的每一次调用都必须还是 DashScopeException：
        // 业务全是 catch (DashScopeException)，漏裸 WebSocketException 等于异常直接穿顶。
        var exSend = await Assert.ThrowsAsync<DashScopeException>(
            () => asr.SendAudioAsync(new byte[640]));
        Assert.Equal(DashScopeErrorCode.SocketClosed, exSend.Code);
        var ex = await Assert.ThrowsAsync<DashScopeException>(() => asr.StopAsync());
        Assert.True(ex.Code is DashScopeErrorCode.NetworkError or DashScopeErrorCode.SocketClosed);
    }

    [Fact]
    public async Task Tts_ContinueTaskBinaryAudioAndBilledCharacters()
    {
        using var server = MiniWebSocketServer.Start();
        var accept = server.AcceptAsync();
        await using var tts = new CosyVoiceSpeechSynthesizer(new CosyVoiceSynthesizerOptions
        {
            ApiKey = Key,
            Url = WsUrl(server.Port, "/dashscope/api-ws/v1/inference"),
            Model = "cosyvoice-v2",
            Voice = "longxiaochun",
            Format = "pcm",
            SampleRate = 22050,
        });

        var phases = new List<SynthesisSentencePhase>();
        int? billed = null;
        var audio = new MemoryStream();
        tts.SentenceProgress += (_, e) =>
        {
            phases.Add(e.Phase);
            billed = e.BilledCharacters ?? billed;
        };
        tts.AudioReceived += (_, chunk) => audio.Write(chunk.Span);

        var startTask = tts.StartAsync();
        await accept;
        var runTask = JsonNode.Parse(await server.ReceiveTextAsync())!;
        Assert.Equal("tts", runTask.At("payload", "task").AsString());
        Assert.Equal("SpeechSynthesizer", runTask.At("payload", "function").AsString());
        Assert.Equal("PlainText", runTask.At("payload", "parameters", "text_type").AsString());
        Assert.Equal("longxiaochun", runTask.At("payload", "parameters", "voice").AsString());
        var taskId = runTask.At("header", "task_id").AsString()!;

        await server.SendTextAsync(DashFrames.TaskStarted(taskId));
        await startTask;

        await tts.SendTextAsync("你好世界");
        var cont = JsonNode.Parse(await server.ReceiveTextAsync())!;
        Assert.Equal("continue-task", cont.At("header", "action").AsString());
        Assert.Equal(taskId, cont.At("header", "task_id").AsString());
        Assert.Equal("你好世界", cont.At("payload", "input", "text").AsString());

        await server.SendTextAsync(DashFrames.ResultGenerated(taskId,
            """{"output":{"type":"sentence-begin","original_text":"你好世界","sentence":{"index":0}}}"""));
        await server.SendBinaryAsync(new byte[] { 0x11, 0x22, 0x33, 0x44 });
        await server.SendTextAsync(DashFrames.ResultGenerated(taskId,
            """{"output":{"type":"sentence-synthesis","sentence":{"index":0}}}"""));
        await server.SendBinaryAsync(new byte[] { 0x55, 0x66 });
        await server.SendTextAsync(DashFrames.ResultGenerated(taskId,
            """{"output":{"type":"sentence-end","sentence":{"index":0}},"usage":{"characters":4}}"""));
        await Wait.UntilAsync(() => phases.Contains(SynthesisSentencePhase.End));

        var stopTask = tts.StopAsync();
        var finish = JsonNode.Parse(await server.ReceiveTextAsync())!;
        Assert.Equal("finish-task", finish.At("header", "action").AsString());
        await server.SendTextAsync(DashFrames.TaskFinished(taskId));
        await stopTask;

        Assert.Equal(new byte[] { 0x11, 0x22, 0x33, 0x44, 0x55, 0x66 }, audio.ToArray());
        Assert.Equal(4, billed);
        Assert.Equal(new[]
        {
            SynthesisSentencePhase.Begin, SynthesisSentencePhase.Synthesis, SynthesisSentencePhase.End,
        }, phases.ToArray());
    }

    [Fact]
    public async Task Tts_StreamAudioAsync_ConvenienceApi()
    {
        using var server = MiniWebSocketServer.Start();
        var accept = server.AcceptAsync();
        await using var tts = new CosyVoiceSpeechSynthesizer(new CosyVoiceSynthesizerOptions
        {
            ApiKey = Key,
            Url = WsUrl(server.Port, "/dashscope/api-ws/v1/inference"),
        });

        var send = tts.SynthesizeAsync(new[] { "第一段", "第二段" }, TimeSpan.Zero);
        await accept;
        var runTask = JsonNode.Parse(await server.ReceiveTextAsync())!;
        var taskId = runTask.At("header", "task_id").AsString()!;
        await server.SendTextAsync(DashFrames.TaskStarted(taskId));

        var heard = new List<string>();
        for (int i = 0; i < 2; i++)
        {
            var frame = JsonNode.Parse(await server.ReceiveTextAsync())!;
            Assert.Equal("continue-task", frame.At("header", "action").AsString());
            heard.Add(frame.At("payload", "input", "text").AsString()!);
            await server.SendBinaryAsync(new byte[] { (byte)(i + 1), 0x7F });
        }

        var finish = JsonNode.Parse(await server.ReceiveTextAsync())!;
        Assert.Equal("finish-task", finish.At("header", "action").AsString());
        await server.SendTextAsync(DashFrames.TaskFinished(taskId));

        Assert.Equal(new byte[] { 1, 0x7F, 2, 0x7F }, await send);
        Assert.Equal(new[] { "第一段", "第二段" }, heard.ToArray());
    }

    [Fact]
    public async Task Tts_TaskFailed_PropagatesFromSynthesize()
    {
        using var server = MiniWebSocketServer.Start();
        var accept = server.AcceptAsync();
        await using var tts = new CosyVoiceSpeechSynthesizer(new CosyVoiceSynthesizerOptions
        {
            ApiKey = Key,
            Url = WsUrl(server.Port, "/dashscope/api-ws/v1/inference"),
        });

        var send = tts.SynthesizeAsync(new[] { "文本" }, TimeSpan.Zero);
        await accept;
        var taskId = JsonNode.Parse(await server.ReceiveTextAsync())!
            .At("header", "task_id").AsString()!;
        await server.SendTextAsync(DashFrames.TaskStarted(taskId));
        await server.ReceiveTextAsync(); // continue-task
        await server.SendTextAsync(DashFrames.TaskFailed(taskId, "Throttling", "quota exceeded"));

        var ex = await Assert.ThrowsAsync<DashScopeException>(() => send);
        Assert.Equal(DashScopeErrorCode.ServerError, ex.Code);
        Assert.Equal("Throttling", ex.ServerErrorCode);
    }

    [Fact]
    public async Task Sambert_Synthesize_OneShotRunTask_NoContinueOrFinishFrames()
    {
        using var server = MiniWebSocketServer.Start();
        var accept = server.AcceptAsync();
        await using var tts = new SambertSpeechSynthesizer(new SambertSynthesizerOptions
        {
            ApiKey = Key,
            Url = WsUrl(server.Port, "/dashscope/api-ws/v1/inference"),
            Model = "sambert-zhichu-v1",
            Format = "mp3",
            SampleRate = 48000,
            WordTimestampEnabled = true,
        });

        var stamps = new List<SambertSentenceEventArgs>();
        tts.SentenceTimestamps += (_, e) => stamps.Add(e);
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        tts.SynthesisCompleted += (_, _) => done.TrySetResult();

        var send = tts.SynthesizeAsync("白日依山尽。");
        await accept;
        var runTask = JsonNode.Parse(await server.ReceiveTextAsync())!;
        Assert.Equal("run-task", runTask.At("header", "action").AsString());
        Assert.Equal("out", runTask.At("header", "streaming").AsString()); // 单发方言，不是 duplex
        var taskId = runTask.At("header", "task_id").AsString()!;
        Assert.Equal(tts.TaskId, taskId);
        Assert.Equal("白日依山尽。", runTask.At("payload", "input", "text").AsString());
        Assert.False(runTask.At("payload", "parameters").Has("voice"));

        await server.SendTextAsync(DashFrames.TaskStarted(taskId));
        await server.SendBinaryAsync(new byte[] { 1, 2, 3 });
        await server.SendTextAsync(DashFrames.ResultGenerated(taskId,
            """{"output":{"sentence":{"begin_time":0,"end_time":1162,"words":[{"text":"白","begin_time":0,"end_time":263}]}},"usage":{"characters":6}}"""));
        // 真机形状：Sambert 的 task-finished usage 只有 characters（按字符计费）
        await server.SendTextAsync(DashFrames.TaskFinished(taskId, """{"usage":{"characters":7}}"""));

        Assert.Equal(new byte[] { 1, 2, 3 }, await send);
        await done.Task;
        Assert.Single(stamps);
        Assert.Equal(1162, stamps[0].EndTimeMs);
        Assert.Equal(6, stamps[0].BilledCharacters);
        Assert.Equal(7, tts.Usage?.Characters); // 收尾后的整段合计
        Assert.Equal("字符 7", tts.Usage?.ToString());

        // 全程客户端只发过这一条文本帧：Sambert 没有 continue-task / finish-task
        Assert.Equal(new[] { "run-task" },
            server.ReceivedTexts
                .Select(t => JsonNode.Parse(t)!.At("header", "action").AsString())
                .ToArray());
    }

    [Fact]
    public async Task Sambert_TaskFailed_PropagatesFromSynthesize()
    {
        using var server = MiniWebSocketServer.Start();
        var accept = server.AcceptAsync();
        await using var tts = new SambertSpeechSynthesizer(new SambertSynthesizerOptions
        {
            ApiKey = Key,
            Url = WsUrl(server.Port, "/dashscope/api-ws/v1/inference"),
        });

        var send = tts.SynthesizeAsync("文本");
        await accept;
        var runTask = JsonNode.Parse(await server.ReceiveTextAsync())!;
        var taskId = runTask.At("header", "task_id").AsString()!;
        // 真机形态：duplex 方言误调 Sambert 时服务端就是这么回的
        await server.SendTextAsync(DashFrames.TaskFailed(taskId, "InvalidParameter", "Request text is invalid!"));

        var ex = await Assert.ThrowsAsync<DashScopeException>(() => send);
        Assert.Equal(DashScopeErrorCode.ServerError, ex.Code);
        Assert.Equal("InvalidParameter", ex.ServerErrorCode);
    }

    [Fact]
    public async Task Tts_StopAsync_ExposesTokenUsage()
    {
        using var server = MiniWebSocketServer.Start();
        var accept = server.AcceptAsync();
        await using var tts = new CosyVoiceSpeechSynthesizer(new CosyVoiceSynthesizerOptions
        {
            ApiKey = Key,
            Url = WsUrl(server.Port, "/dashscope/api-ws/v1/inference"),
        });

        var send = tts.SynthesizeAsync(new[] { "今天天气不错。" }, TimeSpan.Zero);
        await accept;
        var taskId = JsonNode.Parse(await server.ReceiveTextAsync())!
            .At("header", "task_id").AsString()!;
        await server.SendTextAsync(DashFrames.TaskStarted(taskId));
        await server.ReceiveTextAsync(); // continue-task
        await server.ReceiveTextAsync(); // finish-task
        // 真机形状：qwen-audio 线 task-finished 的 usage 同时带 tokens 与 characters
        await server.SendTextAsync(DashFrames.TaskFinished(taskId,
            """{"usage":{"input_tokens":14,"output_tokens":32,"total_tokens":46,"characters":26}}"""));
        await send;

        Assert.NotNull(tts.Usage);
        Assert.Equal(46, tts.Usage!.TotalTokens);
        Assert.Equal(26, tts.Usage.Characters);
        Assert.Equal("字符 26，token 14+32=46", tts.Usage.ToString());
    }

    [Fact]
    public async Task QwenChat_SessionHandshakeAudioAndFinish()
    {
        using var server = MiniWebSocketServer.Start();
        var accept = server.AcceptAsync();
        await using var chat = new QwenRealtimeConversation(new QwenRealtimeConversationOptions
        {
            ApiKey = Key,
            Url = WsUrl(server.Port, "/dashscope/api-ws/v1/realtime"),
            Model = "qwen-audio-3.1-realtime-plus",
            Voice = "Tina",
            FinishMode = QwenRealtimeFinishMode.FinishAndWait, // 本例验证等待回执的路径
        });

        string? readySession = null;
        var transcript = new List<string>();
        var text = new StringBuilder();
        var pcm = new MemoryStream();
        chat.SessionReady += (_, id) => readySession = id;
        chat.UserTranscriptUpdated += (_, e) => transcript.Add(e.Text);
        chat.AssistantTextDelta += (_, e) => text.Append(e.Delta);
        chat.AssistantAudioChunk += (_, e) => pcm.Write(e.Pcm);
        QwenResponseSummary? summary = null;
        chat.ResponseCompleted += (_, s) => summary = s;

        var connect = chat.ConnectAsync();
        await accept;
        Assert.Contains("model=qwen-audio-3.1-realtime-plus", server.HandshakeTarget);
        Assert.Equal($"bearer {Key}", server.HandshakeHeaders["Authorization"]);
        Assert.Equal(DashScopeInfo.SdkClient, server.HandshakeHeaders[DashScopeInfo.SdkClientHeader]);

        await server.SendTextAsync(
            """{"type":"session.created","event_id":"evt_1","session":{"id":"sess_test_1"}}""");
        await connect;
        Assert.Equal("sess_test_1", readySession);

        var update = JsonNode.Parse(await server.ReceiveTextAsync())!;
        Assert.Equal("session.update", update.At("type").AsString());
        Assert.Equal("server_vad", update.At("session", "turn_detection", "type").AsString());

        var frame = new byte[640];
        Array.Fill(frame, (byte)0xAB);
        await chat.AppendAudioAsync(frame);
        var append = JsonNode.Parse(await server.ReceiveTextAsync())!;
        Assert.Equal("input_audio_buffer.append", append.At("type").AsString());
        Assert.Equal(frame, Convert.FromBase64String(append.At("audio").AsString()!));

        // 下行事件流：VAD → 识别增量（stash 怪癖）→ 应答文本/音频 → response.done
        await server.SendTextAsync(
            """{"type":"input_audio_buffer.speech_started","item_id":"item_1","audio_start_ms":120}""");
        await server.SendTextAsync(
            """{"type":"conversation.item.input_audio_transcription.text","item_id":"item_1","text":"","stash":"你好"}""");
        await server.SendTextAsync(
            """{"type":"conversation.item.input_audio_transcription.completed","item_id":"item_1","transcript":"你好。"}""");
        await server.SendTextAsync(
            """{"type":"response.audio_transcript.delta","delta":"你好，"}""");
        await server.SendTextAsync(
            "{\"type\":\"response.audio.delta\",\"delta\":\"" +
            Convert.ToBase64String(new byte[] { 1, 2, 3, 4 }) + "\"}");
        await server.SendTextAsync(
            """{"type":"response.done","response":{"status":"completed","usage":{"total_tokens":30,"input_tokens":10,"output_tokens":20,"input_tokens_details":{"audio_tokens":6},"output_tokens_details":{"audio_tokens":12}}}}""");
        await Wait.UntilAsync(() => summary is not null);

        Assert.Equal("你好", Assert.Single(transcript));
        Assert.Equal("你好，", text.ToString());
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, pcm.ToArray());
        Assert.Equal("completed", summary!.Status);
        Assert.Equal(30, summary.TotalTokens);
        Assert.Equal(6, summary.AudioInputTokens);
        Assert.Equal(12, summary.AudioOutputTokens);

        var finishTask = chat.FinishAsync();
        var finish = JsonNode.Parse(await server.ReceiveTextAsync())!;
        Assert.Equal("session.finish", finish.At("type").AsString());
        await server.SendTextAsync("""{"type":"session.finished"}""");
        await finishTask;
    }

    /// <summary>
    /// 收尾时机回归：应答音频必须整段落地之后再 finish。真机对照实测，推完立刻 finish
    /// 时下行 0 字节、连应答文本都没有；先等 response.done 再收尾，同一份素材能拿到
    /// 30 万~90 万字节。协议层的原因是：finish 一发出（qwen-audio-*-realtime 还会直接断连）
    /// 服务端就停止下发本轮，之后到达的帧调用方再也收不到。等完再收的顺序在这里钉住，
    /// 示例 CLI 与 usage.md §5.5 都按这个顺序写。
    /// </summary>
    [Fact]
    public async Task QwenChat_FinishAfterResponseDone_KeepsWholeReply()
    {
        using var server = MiniWebSocketServer.Start();
        var accept = server.AcceptAsync();
        await using var chat = new QwenRealtimeConversation(new QwenRealtimeConversationOptions
        {
            ApiKey = Key,
            Url = WsUrl(server.Port, "/dashscope/api-ws/v1/realtime"),
            Model = "qwen-audio-3.1-realtime-plus",
            Voice = "longanfengyue_v3.1",
            // 不覆盖：默认就是 FinishWithoutWait，发完 session.finish 即断
            StopTimeout = TimeSpan.FromSeconds(5),
        });
        Assert.Equal(QwenRealtimeFinishMode.FinishWithoutWait, chat.FinishMode);

        var pcm = new MemoryStream();
        string? reply = null;
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        chat.AssistantAudioChunk += (_, e) => pcm.Write(e.Pcm);
        chat.AssistantTextCompleted += (_, e) => reply = e.Text;
        chat.ResponseCompleted += (_, _) => done.TrySetResult();

        var connect = chat.ConnectAsync();
        await accept;
        await server.SendTextAsync("""{"type":"session.created","session":{"id":"sess_order"}}""");
        await connect;
        await server.ReceiveTextAsync(); // session.update

        // 服务端开这一轮并持续吐音频；response.done 之前收尾就会截断
        await server.SendTextAsync("""{"type":"response.created","response":{"id":"resp_1"}}""");
        await server.SendTextAsync("""{"type":"response.audio_transcript.delta","delta":"天气"}""");
        await server.SendTextAsync(
            "{\"type\":\"response.audio.delta\",\"delta\":\"" +
            Convert.ToBase64String(new byte[] { 1, 2, 3, 4 }) + "\"}");
        await server.SendTextAsync("""{"type":"response.audio_transcript.done","transcript":"天气不错"}""");
        await server.SendTextAsync(
            "{\"type\":\"response.audio.delta\",\"delta\":\"" +
            Convert.ToBase64String(new byte[] { 5, 6 }) + "\"}");
        await server.SendTextAsync("""{"type":"response.done","response":{"status":"completed"}}""");

        var arrived = await Task.WhenAny(done.Task, Task.Delay(5000));
        Assert.Same(done.Task, arrived);      // 本轮真的收到了 response.done（不是超时兜过去）
        await chat.FinishAsync();                               // ……再收尾

        Assert.Equal(new byte[] { 1, 2, 3, 4, 5, 6 }, pcm.ToArray()); // 两帧音频一字节不少
        Assert.Equal("天气不错", reply);
        var finish = JsonNode.Parse(await server.ReceiveTextAsync())!;
        Assert.Equal("session.finish", finish.At("type").AsString());
        await server.ExpectClosedAsync(); // FinishWithoutWait：发完即断，不会再收任何帧
    }

    /// <summary>服务端把一轮标为 failed 时，response.done 里的 status_details 透出到 FailureReason。</summary>
    [Fact]
    public async Task QwenChat_FailedResponse_CarriesReason()
    {
        using var server = MiniWebSocketServer.Start();
        var accept = server.AcceptAsync();
        await using var chat = new QwenRealtimeConversation(new QwenRealtimeConversationOptions
        {
            ApiKey = Key,
            Url = WsUrl(server.Port, "/dashscope/api-ws/v1/realtime"),
            Model = "qwen-audio-3.1-realtime-plus",
        });

        QwenResponseSummary? summary = null;
        chat.ResponseCompleted += (_, s) => summary = s;

        var connect = chat.ConnectAsync();
        await accept;
        await server.SendTextAsync("""{"type":"session.created","session":{"id":"sess_failed"}}""");
        await connect;
        await server.ReceiveTextAsync(); // session.update

        await server.SendTextAsync(
            "{\"type\":\"response.done\",\"response\":{\"status\":\"failed\"," +
            "\"status_details\":{\"type\":\"server_busy\",\"error\":{\"code\":\"503\",\"message\":\"engine unavailable\"}}}}");
        await Wait.UntilAsync(() => summary is not null);

        Assert.Equal("failed", summary!.Status);
        Assert.Equal("type=server_busy; error_code=503; error_message=engine unavailable", summary.FailureReason);
        Assert.Null(summary.TotalTokens); // failed 轮次没有 usage
    }

    /// <summary>qwen-audio-*-realtime：接受 session.finish 但不回 session.finished，发完即断、不死等。</summary>
    [Fact]
    public async Task QwenChat_FinishWithoutWait_SendsFrameAndReturns()
    {
        using var server = MiniWebSocketServer.Start();
        var accept = server.AcceptAsync();
        await using var chat = new QwenRealtimeConversation(new QwenRealtimeConversationOptions
        {
            ApiKey = Key,
            Url = WsUrl(server.Port, "/dashscope/api-ws/v1/realtime"),
            Model = "qwen-audio-3.0-realtime-plus",
            StopTimeout = TimeSpan.FromSeconds(30), // 误走等待路径就会挂满 30s 超时失败
        });
        Assert.Equal(QwenRealtimeFinishMode.FinishWithoutWait, chat.FinishMode);

        var connect = chat.ConnectAsync();
        await accept;
        await server.SendTextAsync(
            """{"type":"session.created","session":{"id":"sess_nofin"}}""");
        await connect;
        await server.ReceiveTextAsync(); // session.update

        await chat.FinishAsync(); // 服务端不回任何帧，也应立即返回

        var finish = JsonNode.Parse(await server.ReceiveTextAsync())!;
        Assert.Equal("session.finish", finish.At("type").AsString());
        await server.ExpectClosedAsync(); // 客户端主动断开
    }

    /// <summary>qwen3.x omni-realtime：服务端拒绝 session.finish，收尾只关连接、不发协议帧。</summary>
    [Fact]
    public async Task QwenChat_OmniModel_ClosesWithoutFinishFrame()
    {
        using var server = MiniWebSocketServer.Start();
        var accept = server.AcceptAsync();
        await using var chat = new QwenRealtimeConversation(new QwenRealtimeConversationOptions
        {
            ApiKey = Key,
            Url = WsUrl(server.Port, "/dashscope/api-ws/v1/realtime"),
            Model = "qwen3.5-omni-plus-realtime",
            StopTimeout = TimeSpan.FromSeconds(30), // 误发 finish 或误等待都会体现在断连前的帧序列上
        });
        Assert.Equal(QwenRealtimeFinishMode.CloseOnly, chat.FinishMode);

        var connect = chat.ConnectAsync();
        await accept;
        await server.SendTextAsync(
            """{"type":"session.created","session":{"id":"sess_omni"}}""");
        await connect;
        await server.ReceiveTextAsync(); // session.update

        await chat.FinishAsync();

        await server.ExpectClosedAsync();
        Assert.DoesNotContain(server.ReceivedTexts,
            t => t.Contains("session.finish", StringComparison.Ordinal));
    }

    /// <summary>等待回执时，服务端以关连接代替 session.finished → 按正常结束收敛，不报 240093。</summary>
    [Fact]
    public async Task QwenChat_FinishAndWait_ServerCloseInsteadOfFinished_IsNormalEnd()
    {
        using var server = MiniWebSocketServer.Start();
        var accept = server.AcceptAsync();
        await using var chat = new QwenRealtimeConversation(new QwenRealtimeConversationOptions
        {
            ApiKey = Key,
            Url = WsUrl(server.Port, "/dashscope/api-ws/v1/realtime"),
            Model = "qwen3-asr-flash-realtime",
            FinishMode = QwenRealtimeFinishMode.FinishAndWait,
            StopTimeout = TimeSpan.FromSeconds(30), // 回归时会挂满 30s 才失败，由耗时断言先抓出来
        });

        var connect = chat.ConnectAsync();
        await accept;
        await server.SendTextAsync(
            """{"type":"session.created","session":{"id":"sess_close"}}""");
        await connect;
        await server.ReceiveTextAsync(); // session.update

        var errorFired = false;
        chat.ErrorOccurred += (_, _) => errorFired = true;

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var finishTask = chat.FinishAsync();
        var finish = JsonNode.Parse(await server.ReceiveTextAsync())!;
        Assert.Equal("session.finish", finish.At("type").AsString());
        server.CloseConnection(); // 服务端以关连接代替 session.finished
        await finishTask;
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5),
            $"关连接后应立即收尾，实际耗时 {sw.Elapsed.TotalSeconds:0.##}s");

        Assert.False(errorFired); // 收尾阶段的断连不算故障
    }

    [Fact]
    public async Task QwenChat_FunctionCallAndErrorEvent()
    {
        using var server = MiniWebSocketServer.Start();
        var accept = server.AcceptAsync();
        await using var chat = new QwenRealtimeConversation(new QwenRealtimeConversationOptions
        {
            ApiKey = Key,
            Url = WsUrl(server.Port, "/dashscope/api-ws/v1/realtime"),
            TurnDetectionMode = QwenTurnDetectionMode.PushToTalk,
        });

        QwenFunctionCallEventArgs? call = null;
        DashScopeErrorEventArgs? error = null;
        chat.FunctionCallReceived += (_, e) => call = e;
        chat.ErrorOccurred += (_, e) => error = e;

        var connect = chat.ConnectAsync();
        await accept;
        await server.SendTextAsync("""{"type":"session.created","session":{"id":"sess_2"}}""");
        await connect;

        var update = JsonNode.Parse(await server.ReceiveTextAsync())!;
        Assert.True(update.At("session").Has("turn_detection"));
        Assert.Null(update.At("session", "turn_detection")); // push-to-talk = 显式 null

        await server.SendTextAsync(
            """{"type":"response.done","response":{"status":"completed","output":[{"type":"function_call","call_id":"call_9","name":"get_weather","arguments":"{\"city\":\"杭州\"}"}]}}""");
        await Wait.UntilAsync(() => call is not null);
        Assert.Equal("call_9", call!.CallId);
        Assert.Equal("get_weather", call.Name);

        await chat.SendFunctionCallOutputAsync("call_9", """{"result":"晴"}""");
        var created = JsonNode.Parse(await server.ReceiveTextAsync())!;
        Assert.Equal("conversation.item.create", created.At("type").AsString());
        Assert.Equal("function_call_output", created.At("item", "type").AsString());
        Assert.Equal("call_9", created.At("item", "call_id").AsString());
        Assert.Equal("""{"result":"晴"}""", created.At("item", "output").AsString());

        await server.SendTextAsync(
            """{"type":"error","error":{"code":"InvalidPayload","message":"bad session"}}""");
        await Wait.UntilAsync(() => error is not null);
        Assert.Equal("InvalidPayload", error!.ServerErrorCode);
    }

    [Fact]
    public async Task QwenTranslate_SessionUpdateAndFinish()
    {
        using var server = MiniWebSocketServer.Start();
        var accept = server.AcceptAsync();
        await using var tr = new QwenLiveTranslator(new QwenLiveTranslateOptions
        {
            ApiKey = Key,
            Url = WsUrl(server.Port, "/dashscope/api-ws/v1/realtime"),
            SourceLanguage = "zh",
            TargetLanguage = "en",
        });

        var translated = new StringBuilder();
        tr.TranslationTextDelta += (_, e) => translated.Append(e.Delta);
        tr.SourceTranscriptUpdated += (_, e) => translated.Append('|').Append(e.Text);

        var connect = tr.ConnectAsync();
        await accept;
        await server.SendTextAsync("""{"type":"session.created","session":{"id":"sess_tr"}}""");
        await connect;

        var update = JsonNode.Parse(await server.ReceiveTextAsync())!;
        Assert.Equal("session.update", update.At("type").AsString());
        Assert.Equal("en", update.At("session", "translation", "language").AsString());
        Assert.Equal("zh", update.At("session", "input_audio_transcription", "language").AsString());
        Assert.Equal("server_vad", update.At("session", "turn_detection", "type").AsString());

        await tr.AppendAudioAsync(new byte[] { 7, 7, 7 });
        var append = JsonNode.Parse(await server.ReceiveTextAsync())!;
        Assert.Equal("input_audio_buffer.append", append.At("type").AsString());

        await server.SendTextAsync(
            """{"type":"conversation.item.input_audio_transcription.text","stash":"你好"}""");
        await server.SendTextAsync(
            """{"type":"response.text.delta","delta":"Hello"}""");
        await Wait.UntilAsync(() => translated.Length > 0);
        Assert.Contains("你好", translated.ToString());
        Assert.Contains("Hello", translated.ToString());

        var finishTask = tr.FinishAsync();
        Assert.Equal("session.finish",
            JsonNode.Parse(await server.ReceiveTextAsync())!.At("type").AsString());
        await server.SendTextAsync("""{"type":"session.finished"}""");
        await finishTask;
    }
}
