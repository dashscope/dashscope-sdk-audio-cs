// Copyright (c) Alibaba, Inc. and its affiliates.
using System.Text;
using System.Text.Json.Nodes;
using DashScope;
using DashScope.Internal;
using DashScope.Qwen;

namespace DashScope.Tests;

/// <summary>
/// Qwen-Audio-Live 全双工方言（qwen-audio-*-live）。对照 Ruby 版 test/run.rb 的
/// 「== Live 全双工方言 ==」段：session.update 必选字段落位、双工/server_vad/省略
/// 三种轮次检测、两条默认组合、族名判定（含日期快照，不误伤 *-realtime）、
/// 对话面与 Live 面名字互斥拦截、responses 委派缺后台模型拦截，
/// 外加 session.closed 终态回执的端到端时序（回环服务器，不联网）。
/// 协议事实全部来自 2026-11-24 真机实测（三端同一批验证）。
/// </summary>
public class QwenLiveTests
{
    private const string Key = "sk-test";

    // ---------------- session.update：必选字段与轮次三态 ----------------

    [Fact]
    public void BuildSessionUpdate_31Front_ResponsesDelegation_ServerVad()
    {
        var update = JsonNode.Parse(QwenLiveConversation.BuildSessionUpdate(
            new QwenLiveConversationOptions
            {
                FrontModel = "qwen-audio-3.1-realtime-flash",
                Delegation = QwenLiveDelegationMode.Responses,
                ResponsesModel = "qwen4-max",
                Voice = "longanfengyue_v3.1",
                TurnDetectionMode = QwenLiveTurnMode.ServerVad,
            })!)!;

        // session.model（前台模型）与 delegation 是服务端必选，缺一个直接拒会话
        Assert.Equal("session.update", update.At("type").AsString());
        Assert.Equal("qwen-audio-3.1-realtime-flash", update.At("session", "model").AsString());
        Assert.Equal("responses", update.At("session", "delegation", "type").AsString());
        Assert.Equal("qwen4-max", update.At("session", "delegation", "responses", "model").AsString());
        Assert.Equal("server_vad", update.At("session", "turn_detection", "type").AsString());
        // server_vad 不给 VadSilenceMs 时落回服务端默认 800（真机实测口径）
        Assert.Equal(800, update.At("session", "turn_detection", "silence_duration_ms").AsInt());
        Assert.Equal("longanfengyue_v3.1", update.At("session", "voice").AsString());
    }

    [Fact]
    public void BuildSessionUpdate_Defaults_40Front_Duplex_Client_NoVoice()
    {
        var update = JsonNode.Parse(QwenLiveConversation.BuildSessionUpdate(
            new QwenLiveConversationOptions())!)!;
        var session = update.At("session")!.AsObject();

        Assert.Equal("qwen-audio-4.0-realtime-preview", session["model"].AsString());
        Assert.Equal("duplex", session.At("turn_detection", "type").AsString());
        Assert.Equal("client", session.At("delegation", "type").AsString());
        // 音色不下发时服务端按前台模型线取默认（4.0 线默认 yunshu），客户端不替客户猜
        Assert.False(session.Has("voice"));
        Assert.False(session.Has("instructions"));
        Assert.DoesNotContain("responses", session.At("delegation").Keys());
        var modalities = (JsonArray)session["modalities"]!;
        Assert.Equal(new[] { "text", "audio" }, modalities.Select(n => n!.GetValue<string>()).ToArray());
    }

    [Fact]
    public void BuildSessionUpdate_TurnDetectionNull_FieldOmitted()
    {
        var update = JsonNode.Parse(QwenLiveConversation.BuildSessionUpdate(
            new QwenLiveConversationOptions
            {
                TurnDetectionMode = null,
            })!)!;
        var session = update.At("session")!.AsObject();

        // 省略 turn_detection ≠ 显式 null：取服务端默认（实测 duplex）
        Assert.False(session.Has("turn_detection"));
    }

    // ---------------- 族名判定（含快照/变体，不误伤 realtime） ----------------

    [Theory]
    [InlineData("qwen-audio-3.1-live", true)]                    // 现网唯一在册入口（真机）
    [InlineData("qwen-audio-3.1-live-2026-11-20", true)]         // 日期快照变体
    [InlineData("qwen-audio-4.0-live", true)]                    // 命名规则命中（URL 无此名是服务端侧问题）
    [InlineData("qwen-audio-3.1-live-max", true)]                // 作品变体后缀
    [InlineData("qwen-audio-3.1-realtime-plus", false)]          // 对话面不许误伤
    [InlineData("qwen-audio-3.1-realtime-flash", false)]         // 同上（它也是 Live 的前台模型名）
    [InlineData("qwen-audio-3.1-tts-flash", false)]              // 合成族
    [InlineData("qwen-audio-live", false)]                       // 缺版本段
    [InlineData("fun-audiochat", false)]
    public void LiveFamilyMatching(string model, bool expected)
        => Assert.Equal(expected, ModelRouting.IsQwenAudioLiveModel(model));

    // ---------------- 两面名字互斥 + responses 缺后台模型：本地拦截 ----------------

    [Fact]
    public void Live_NonLiveModelName_RejectedLocally()
    {
        var ex = Assert.Throws<DashScopeException>(() => new QwenLiveConversation(
            new QwenLiveConversationOptions { ApiKey = Key, Model = "qwen-audio-3.1-realtime-plus" }));
        Assert.Equal(DashScopeErrorCode.IllegalParam, ex.Code);   // 240002
        Assert.Contains("QwenRealtimeConversation", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Conversation_LiveModelName_RejectedLocally()
    {
        var ex = Assert.Throws<DashScopeException>(() => new QwenRealtimeConversation(
            new QwenRealtimeConversationOptions { ApiKey = Key, Model = "qwen-audio-3.1-live" }));
        Assert.Equal(DashScopeErrorCode.IllegalParam, ex.Code);
        Assert.Contains("QwenLiveConversation", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Live_ResponsesDelegationWithoutBackendModel_RejectedLocally()
    {
        var ex = Assert.Throws<DashScopeException>(() => new QwenLiveConversation(
            new QwenLiveConversationOptions { ApiKey = Key, Delegation = QwenLiveDelegationMode.Responses }));
        Assert.Equal(DashScopeErrorCode.IllegalParam, ex.Code);
        Assert.Contains("ResponsesModel", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Live_FinishMode_AlwaysFinishAndWait()
    {
        // live 方言收尾恒为「发 session.close 等 session.closed」，与 GetRealtimeFinishMode 的三态分流无关
        Assert.Equal(QwenRealtimeFinishMode.FinishAndWait,
            new QwenLiveConversation(new QwenLiveConversationOptions { ApiKey = Key }).FinishMode);
    }

    // ---------------- 端到端时序：回环 WebSocket 服务器（离线） ----------------

    /// <summary>
    /// 真机实测必修点：服务端发出 session.closed 后**不会及时关 TCP**。
    /// FINISH_WAIT 收到 session.closed 即放行收尾并本端主动断连——回归成只认
    /// session.finished 的话，这个用例会挂满 StopTimeout 报 240093。
    /// </summary>
    [Fact]
    public async Task Live_FullSequence_AppendEventsAndClosedEndsSession()
    {
        using var server = MiniWebSocketServer.Start();
        var accept = server.AcceptAsync();
        await using var live = new QwenLiveConversation(new QwenLiveConversationOptions
        {
            ApiKey = Key,
            Url = $"ws://127.0.0.1:{server.Port}/dashscope/api-ws/v1/realtime",
            FrontModel = "qwen-audio-3.1-realtime-flash",
            Delegation = QwenLiveDelegationMode.Responses,
            ResponsesModel = "qwen4-max",
            TurnDetectionMode = QwenLiveTurnMode.ServerVad,
            StopTimeout = TimeSpan.FromSeconds(30), // 误走「死等服务端关 TCP」路径会挂满 30s，由耗时断言抓出
        });
        Assert.Equal(QwenRealtimeFinishMode.FinishAndWait, live.FinishMode);

        string? ready = null;
        var user = new StringBuilder();
        var answer = new StringBuilder();
        var pcm = new MemoryStream();
        QwenLiveDelegationSummary? delegation = null;
        QwenFunctionCallEventArgs? call = null;
        string? backendType = null;
        string? rawType = null;
        DashScopeErrorEventArgs? error = null;
        QwenLiveClosedEventArgs? closed = null;
        live.SessionReady += (_, id) => ready = id;
        live.UserTranscriptDelta += (_, e) => user.Append(e.Text);
        live.AssistantTextDelta += (_, e) => answer.Append(e.Text);
        live.AssistantAudioChunk += (_, e) => pcm.Write(e.Pcm);
        live.DelegationCreated += (_, s) => delegation = s;
        live.FunctionCall += (_, e) => call = e;
        live.BackendEvent += (_, e) => backendType = e.Type;
        live.RawServerEvent += (_, e) => rawType = e.Type;
        live.ErrorOccurred += (_, e) => error = e;
        live.Closed += (_, e) => closed = e;

        var connect = live.ConnectAsync();
        await accept;
        // 与对话面同一 realtime 端点，靠 URL query 选模型
        Assert.Contains("model=qwen-audio-3.1-live", server.HandshakeTarget);
        await server.SendTextAsync("""{"type":"session.created","session":{"id":"sess_live_1"}}""");
        await connect;
        Assert.Equal("sess_live_1", ready);

        var update = JsonNode.Parse(await server.ReceiveTextAsync())!;
        Assert.Equal("qwen-audio-3.1-realtime-flash", update.At("session", "model").AsString());
        Assert.Equal("responses", update.At("session", "delegation", "type").AsString());

        // 上行：live 方言事件名（对话面的 input_audio_buffer.append 在这一面会被拒）
        await live.AppendAudioAsync(new byte[] { 1, 2, 3, 4 });
        var append = JsonNode.Parse(await server.ReceiveTextAsync())!;
        Assert.Equal("session.input_audio.append", append.At("type").AsString());
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, Convert.FromBase64String(append.At("audio").AsString()!));

        await live.MuteInputAsync();
        Assert.Equal("session.input_audio.mute",
            JsonNode.Parse(await server.ReceiveTextAsync())!.At("type").AsString());

        await live.SendUserTextAsync("你好");
        var item = JsonNode.Parse(await server.ReceiveTextAsync())!;
        Assert.Equal("session.item.create", item.At("type").AsString());
        Assert.Equal("input_text", ((JsonArray)item.At("item", "content")!)[0]!["type"].AsString());

        await live.SendFunctionCallOutputAsync("call_9", """{"result":"晴"}""");
        var output = JsonNode.Parse(await server.ReceiveTextAsync())!;
        Assert.Equal("function_call_output", output.At("item", "type").AsString());
        Assert.Equal("call_9", output.At("item", "call_id").AsString());

        // 下行方言事件流
        await server.SendTextAsync(
            """{"type":"session.input_transcript.delta","delta":"百炼是","start_ms":0,"end_ms":800}""");
        await server.SendTextAsync(
            """{"type":"session.output_transcript.delta","delta":"百炼是阿里云","start_ms":900,"end_ms":1500}""");
        await server.SendTextAsync(
            "{\"type\":\"session.output_audio.delta\",\"delta\":\"" +
            Convert.ToBase64String(new byte[] { 9, 8, 7 }) + "\",\"start_ms\":900,\"end_ms\":1500}");
        await server.SendTextAsync(
            """{"type":"session.delegation.created","delegation_id":"dlg_1","task_id":"task_1","summary":"查询天气","offset_ms":1200,"context":{"query":"天气"}}""");
        await server.SendTextAsync(
            """{"type":"session.event","event":{"type":"response.output_item.added","item":{"type":"function_call","call_id":"call_9","name":"get_weather","arguments":"{\"city\":\"杭州\"}"}}}""");
        await server.SendTextAsync(
            """{"type":"response.event","event":{"type":"response.completed","response":{"usage":{"total_tokens":7}}}}""");
        await server.SendTextAsync(
            """{"type":"session.input_audio.muted","reason":"client_mute"}""");
        await server.SendTextAsync(
            """{"type":"session.usage.updated","usage":{"seconds":5},"context_window":{"usage_ratio":0.18}}""");
        await server.SendTextAsync(
            """{"type":"error","error":{"code":"unsupported_event","message":"Invalid client event"}}""");
        await Wait.UntilAsync(() => error is not null && delegation is not null && call is not null
                                         && backendType is not null && rawType is not null);

        Assert.Equal("百炼是", user.ToString());
        Assert.Equal("百炼是阿里云", answer.ToString());
        Assert.Equal(new byte[] { 9, 8, 7 }, pcm.ToArray());
        Assert.Equal("dlg_1", delegation!.DelegationId);
        Assert.Equal("查询天气", delegation.Summary);
        Assert.Equal("call_9", call!.CallId);
        Assert.Equal("get_weather", call.Name);
        Assert.Equal("response.completed", backendType);
        Assert.Equal("session.input_audio.muted", rawType);
        Assert.Equal("unsupported_event", error!.ServerErrorCode);
        Assert.Equal(5, live.Usage!.Seconds);
        Assert.Equal(0.18, live.Usage.ContextUsageRatio);

        // 收尾：发 session.close，服务端只回 session.closed、不关 TCP（真机行为）
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var finishTask = live.FinishAsync();
        var close = JsonNode.Parse(await server.ReceiveTextAsync())!;
        Assert.Equal("session.close", close.At("type").AsString());
        await server.SendTextAsync(
            """{"type":"session.closed","reason":"close_requested","session":{"id":"sess_live_1"},"usage":{"seconds":9}}""");
        await finishTask;
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5),
            $"收到 session.closed 应立即收尾断连，实际耗时 {sw.Elapsed.TotalSeconds:0.##}s");

        Assert.Equal("close_requested", closed!.Reason);
        Assert.Equal(9, live.Usage!.Seconds); // 最终计费定稿在 session.closed 报文里
        Assert.Equal(0.18, live.Usage.ContextUsageRatio); // 占比保留 usage.updated 的刷新值

        await server.ExpectClosedAsync(); // SDK 必须本端主动断开，而不是干等服务端的 TCP 关闭
    }

    /// <summary>session.closed 之前服务端已断开路径也不许误报故障（收尾阶段断连按正常结束收敛）。</summary>
    [Fact]
    public async Task Live_FinishServerClosedFirst_NormalEnd()
    {
        using var server = MiniWebSocketServer.Start();
        var accept = server.AcceptAsync();
        await using var live = new QwenLiveConversation(new QwenLiveConversationOptions
        {
            ApiKey = Key,
            Url = $"ws://127.0.0.1:{server.Port}/dashscope/api-ws/v1/realtime",
            StopTimeout = TimeSpan.FromSeconds(30),
        });
        bool faulted = false;
        live.ErrorOccurred += (_, _) => faulted = true;

        var connect = live.ConnectAsync();
        await accept;
        await server.SendTextAsync("""{"type":"session.created","session":{"id":"sess_live_2"}}""");
        await connect;
        await server.ReceiveTextAsync(); // session.update

        var finishTask = live.FinishAsync();
        Assert.Equal("session.close",
            JsonNode.Parse(await server.ReceiveTextAsync())!.At("type").AsString());
        server.CloseConnection(); // 服务端不发 session.closed 直接断：按正常结束收敛
        await finishTask;
        Assert.False(faulted);
    }
}
