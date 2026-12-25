# DashScope 语音 SDK · C# 版

[![License](https://img.shields.io/badge/license-Apache%202.0-blue.svg)](LICENSE)

[English](README.md) | 中文

阿里云百炼（Model Studio / DashScope）语音能力的 C#（.NET）实现：纯托管代码，用
`ClientWebSocket` / `HttpClient` / `System.Text.Json` 直接走 WebSocket / HTTPS 线协议，
**零第三方依赖、零原生库，不含任何本地算法**（无唤醒 / VAD / AEC / 录音 / 音频解码，均为纯云端能力）。
只实现百炼（DashScope）协议，不实现老 NLS 网关协议。

C# 版是 DashScope 语音 SDK 家族（C# / Go / PHP / Ruby）的基准实现：官方
[dashscope-sdk-audio-go](https://github.com/dashscope/dashscope-sdk-audio-go)、
[dashscope-sdk-audio-php](https://github.com/dashscope/dashscope-sdk-audio-php)、
[dashscope-sdk-audio-ruby](https://github.com/dashscope/dashscope-sdk-audio-ruby)
与本 SDK 对齐同一套 240xxx 错误码、模型族路由规则与真机实测结论。

## 能力矩阵

| 能力 | 类 | 通信方式 | 说明 |
| --- | --- | --- | --- |
| 实时语音识别 | `DashScope.Speech.FunAsrSpeechTranscriber` | WebSocket 全双工·任务协议 | run-task / continue-task / finish-task |
| 流式语音合成 | `DashScope.Speech.CosyVoiceSpeechSynthesizer` | WebSocket 全双工·任务协议 | 文本分片上行，二进制音频下行 |
| Sambert 语音合成 | `DashScope.Speech.SambertSpeechSynthesizer` | WebSocket·任务协议（单发式） | `streaming=out`，文本一次交完；发音人=模型名；仅华北2（北京） |
| 录音文件转写（异步） | `DashScope.Transcription.FunAsrFileTranscriber` | HTTPS 提交 + 轮询 | 长音频离线转写，支持说话人分离 |
| 录音文件转写（Flash） | `DashScope.Transcription.FunAsrFlashFileTranscriber` | HTTPS 单次调用（可 SSE） | 本地文件自动转 Data URI |
| 实时语音对话 | `DashScope.Qwen.QwenRealtimeConversation` | WebSocket·会话事件协议 | OpenAI Realtime 风格；函数调用 |
| 全双工语音会话（Live） | `DashScope.Qwen.QwenLiveConversation` | WebSocket·Live 事件方言 | 前台问答 + 任务委派；按会话秒计费 |
| 实时翻译 | `DashScope.Qwen.QwenLiveTranslator` | WebSocket·会话事件协议 | 译文语音与字幕 |

模型族的可用集、默认值与真机状态以 `dashscope models` 现取为准（★=默认，✗=已知不可用别去试）；
逐模型、逐音色的实测状态表与协议细节见 [usage.md](usage.md)。

## 环境要求与安装

- **目标框架 `net8.0;net10.0`**：同一份源码，无 `#if` 分支、无 polyfill 包。net8.0（LTS）为兼容下限，
  包里以 `lib/net8.0` + `lib/net10.0` 两组发布，NuGet 按消费方 TFM 自动选择；
  产物只装了更高版本运行时也能直接跑（`RollForward=Major`）。
- 构建需要 .NET 10 SDK；运行只需 .NET 8 或 .NET 10 运行时。
- 无任何第三方 NuGet 依赖，仅使用 BCL。

```bash
dotnet add package DashScope.Audio
```

内网 / 离线环境：在联网机器下载 `DashScope.Audio.<版本>.nupkg` 后把所在目录挂成本地源
（`dotnet nuget add source <目录>`）；或克隆仓库直接引用源码工程
`src/DashScope/DashScope.csproj`（纯 BCL 单工程，无任何额外依赖）。

API Key 统一通过 `Options.ApiKey` 或环境变量 `DASHSCOPE_API_KEY`（sk-xxx）提供
（在[百炼控制台](https://bailian.console.aliyun.com/)创建）。

## 快速上手

### 实时语音识别

```csharp
using DashScope.Speech;

await using var asr = new FunAsrSpeechTranscriber(new FunAsrTranscriberOptions
{
    ApiKey = "sk-...",
    Model = "qwen-audio-3.1-asr-flash-streaming",   // 或 fun-asr-realtime；-message 默认不出中间结果
    SampleRate = 16000,
});
asr.PartialResult += (_, e) => Console.WriteLine($"[中间] {e.Sentence.Text}");
asr.SentenceEnd   += (_, e) => Console.WriteLine($"[定稿] {e.Sentence.Text}");
asr.Failed        += (_, e) => Console.Error.WriteLine(e);

await asr.StartAsync();                       // 建连 + run-task，等 task-started
await asr.SendAudioAsync(pcmFrame);           // 16k 单声道 16bit PCM，建议 20ms/640B 实时节奏
await asr.StopAsync();                        // finish-task，收完最后一句后返回
```

### 流式语音合成

```csharp
await using var tts = new CosyVoiceSpeechSynthesizer(new CosyVoiceSynthesizerOptions
{
    ApiKey = "sk-...", Model = "qwen-audio-3.1-tts-flash", Voice = "longanfengyue_v3.1",
    Format = "pcm", SampleRate = 22050,
});
// 事件式取音频
tts.AudioReceived += (_, chunk) => fileStream.Write(chunk.Span);
await tts.StartAsync();
await tts.SendTextAsync("今天天气不错");       // 可多次，模拟流式输入
await tts.SendTextAsync("适合出门走走");
await tts.StopAsync();                        // finish-task，等全部音频下发完

// 或一行式：
byte[] pcm = await tts.SynthesizeAsync(["今天天气不错", "适合出门走走"]);
```

`Format=mp3/opus` 时 SDK 直接透传编码分片（不做本地解码），请按流式播放或自行解码。

### Sambert 语音合成

```csharp
await using var tts = new SambertSpeechSynthesizer(new SambertSynthesizerOptions
{
    ApiKey = "sk-...", Model = "sambert-zhichu-v1",   // 发音人 = 模型名，没有 Voice 参数
    Format = "wav", SampleRate = 48000,
});
byte[] wav = await tts.SynthesizeAsync("白日依山尽，黄河入海流。");
```

与 `CosyVoiceSpeechSynthesizer` 的区别：Sambert 是 `streaming=out` 单发协议——文本在 run-task
里一次交完（无 continue/finish），收尾由服务端驱动；一个实例一个任务。仅支持华北2（北京）地域。

### 录音文件转写（异步两段式）

```csharp
using DashScope.Transcription;

using var client = new FunAsrFileTranscriber(new FileTranscriberOptions { ApiKey = "sk-..." });
var outputs = await client.TranscribeAsync(new FileTranscriptionRequest
{
    Model = "qwen-audio-3.1-asr-flash-filetrans",   // 或 fun-asr、paraformer-v2
    FileUrls = ["https://example.com/a.wav"],
    DiarizationEnabled = true,
});
foreach (var (subtask, transcription) in outputs)
    Console.WriteLine(transcription.Transcripts[0].Text);   // 已自动下载解析 transcription_url
```

也可分步：`SubmitAsync` → `WaitForCompletionAsync` → `DownloadTranscriptionAsync`；
`CancelTaskAsync` 对应官方 `POST /api/v1/tasks/{id}/cancel`（仅 PENDING 可取消）。
结果文件是预签名地址，下载时不带 `Authorization`（见「行为要点」）。

### 录音文件转写（Flash 单次同步 / SSE）

```csharp
using var flash = new FunAsrFlashFileTranscriber(new FlashFileTranscriberOptions { ApiKey = "sk-..." });
var result = await flash.TranscribeAsync(new FlashTranscriptionRequest
{
    Model = "qwen-audio-3.1-asr-flash",
    Audio = "/path/to/a.wav",      // 公网 URL / data: URI / 本地路径（自动 Base64）三选一
    Format = "wav",
});
Console.WriteLine(result.Sentence.Text);
// 流式：await foreach (var r in flash.TranscribeStreamingAsync(request)) ...
```

模型名与报文形态的路由规则（`fun-asr` / `fun-asr-flash` / `fun-asr-mtl` 互为前缀，不能用子串匹配）
由 `FunAsrModelRouting` 提供，两个客户端会校验并拒绝走错报文的模型名。

### Qwen 实时对话 / 实时翻译 / Live 全双工会话

```csharp
using DashScope.Qwen;

await using var chat = new QwenRealtimeConversation(new QwenRealtimeConversationOptions
{
    ApiKey = "sk-...", Model = "qwen-audio-3.1-realtime-plus", Voice = "longanfengyue_v3.1",
    TurnDetectionMode = QwenTurnDetectionMode.ServerVad,   // 或 PushToTalk
});
chat.UserTranscriptCompleted += (_, e) => Console.WriteLine($"[我] {e.Text}");
chat.AssistantTextDelta      += (_, e) => Console.Write(e.Delta);
chat.AssistantAudioChunk     += (_, e) => play24k(e.Pcm);   // 24k 单声道 16bit PCM
chat.FunctionCallReceived    += async (_, e) =>
    await chat.SendFunctionCallOutputAsync(e.CallId, "{\"city\":\"杭州\"}");

await chat.ConnectAsync();                                  // session.created + session.update
await chat.AppendAudioAsync(pcmFrame);                      // 16k PCM，base64 内嵌上行
await chat.FinishAsync();   // 收尾方式按模型族自动选择（见「行为要点」）
```

```csharp
await using var tr = new QwenLiveTranslator(new QwenLiveTranslateOptions
{
    ApiKey = "sk-...", SourceLanguage = "zh", TargetLanguage = "en",
});
tr.TranslationTextDelta += (_, e) => Console.Write(e.Delta);
await tr.ConnectAsync();
await tr.AppendAudioAsync(pcmFrame);
await tr.FinishAsync();
```

```csharp
// Qwen-Audio-Live：同一端点、第三套事件方言（qwen-audio-*-live）
await using var live = new QwenLiveConversation(new QwenLiveConversationOptions
{
    ApiKey = "sk-...",
    FrontModel = "qwen-audio-4.0-realtime-preview",   // 必选进 session.update；3.1-flash 须改 ServerVad
    Voice = "yunshu",                                  // 跟前台模型同线，跨线 Unsupported voice
    Delegation = QwenLiveDelegationMode.Client,        // Responses 需 ResponsesModel；None 模型不开口
});
live.AssistantTextDelta  += (_, e) => Console.Write(e.Text);   // 前台字幕（增量）
live.AssistantAudioChunk += (_, e) => play24k(e.Pcm);          // 前台语音（24k）
await live.ConnectAsync();
await live.AppendAudioAsync(pcmFrame);   // session.input_audio.append：16k、40ms/1280B 持续喂帧
await live.FinishAsync();                // session.close → session.closed：最终计费秒随回执落地
Console.WriteLine($"计费 {live.Usage?.Seconds}s（按会话秒，最少 3s）");
```

送完文件尾建议补约 1s 静音帧，否则服务端 VAD 不判尾（Live 面同理，且 duplex 会话必须持续喂帧维持时间线）。

## 示例 CLI

```bash
# 多目标工程，需带 -f（换 -f net8.0 可在 LTS 运行时上验证同一份源码）
dotnet run --project samples/DashScope.Cli -f net10.0 -- <command> [选项]

dashscope asr        --audio speech_16k.pcm
dashscope tts        --text "今天天气不错|适合出门走走" --output out.pcm \
                     --model qwen-audio-3.1-tts-flash --voice longanfengyue_v3.1
dashscope sambert    --text "白日依山尽，黄河入海流。" --output out.wav \
                     --model sambert-zhichu-v1 --sample-rate 48000
dashscope filetrans  --file-url https://example.com/a.wav [--diarization]
dashscope flash      --audio a.wav [--stream]     # 本地裸 pcm/wav 必须带 --sample-rate
dashscope chat       --audio speech_16k.pcm --output response.pcm \
                     [--modalities text,audio] [--push-to-talk] [--tools tools.json]
dashscope live       --audio speech_16k.pcm --output response_24k.pcm \
                     [--front qwen-audio-4.0-realtime-preview] [--delegation client|responses]
dashscope translate  --audio speech_16k.pcm --source zh --target en
dashscope models     [--face asr|tts|sambert|filetrans|flash|chat|live|translate] [--names-only]

# 端到端自循环（不需要外部素材）：先合成再回转识别
dashscope tts   --text "今天天气不错。" --model qwen-audio-3.1-tts-flash --voice longanfengyue_v3.1 \
                --sample-rate 16000 --format pcm --output t.pcm
dashscope asr   --audio t.pcm
dashscope flash --audio t.pcm --format pcm --sample-rate 16000
dashscope chat  --audio t.pcm
dashscope live  --audio t.pcm     # 应答 24k 可再回转写核对：asr --audio live.pcm --sample-rate 24000
```

## 行为要点（真机实测）

- **鉴权头**：WSS 握手 `Authorization: bearer <sk>`（小写）；HTTP 用 `Authorization: Bearer <sk>`。
  网关对大小写语义不同，逐字区分。可选 `X-DashScope-WorkSpace` 头。
- **SDK 身份头**：两条传输（WSS 握手、HTTP）都带
  `x-dashscope-sdk-client: csharp-sdk/<版本>/audio`，与 `java-sdk/*`、`python-sdk/*` 同形。
  版本取自 csproj 的 `<Version>`（单一来源），升版本时该头自动跟随。
- **Realtime 收尾三态**（按模型族自动判定，可用 `Options.FinishMode` 覆盖，CLI 为 `--finish-mode`）：

  | 模型族 | 收尾方式 | 依据（真机行为） |
  | --- | --- | --- |
  | `qwen-audio-*-realtime` | `FinishWithoutWait` | 接受 `session.finish`，但不回 `session.finished`，等就是白等 |
  | `qwen3.x omni-*-realtime` | `CloseOnly` | 直接拒绝：`error: Invalid value: 'session.finish'` |
  | `qwen3-asr/livetranslate-*-realtime`、未知名 | `FinishAndWait` | 回 `session.finished`（翻译族实测如此） |
  | `qwen-audio-*-live`（Live） | 恒 `FinishAndWait`，指令与回执是 `session.close` → `session.closed` | 这一面发 `session.finish` 报 `unsupported_event`；服务端发完 `session.closed` **不即时关 TCP**，通道收到回执即本端主动断连 |

  服务端若以关连接代替 `session.finished`，`FinishAndWait` 也按正常结束收敛，不报 `240093`。
- **Live 方言**（`QwenLiveConversation`）：与会话事件协议互不通用——对话面的
  `input_audio_buffer.append` / `session.finish` 等在 Live 面全部被服务端拒（`unsupported_event`），
  二进制帧同样被拒；两面模型名互斥，传错面在本地被 240002 拦下并指路。
  `session.usage.updated` 约每 5s 上报累计计费秒，定稿秒随 `session.closed` 落地 `Usage`。
- **合成计费分口径**：`qwen-audio-*-tts-*` 按 token 计费，`cosyvoice-*` 与 Sambert 按字符计费；
  任务结束后经 `Usage` / `SynthesisUsage` 透出。
- **音色按模型线分表**：3.1 合成线只认带 `_v3.1` 的音色（跨线报 `Engine error [411]` / `418`），
  3.0 线反过来不认 `_v3.1`；Realtime 对话另有一张表。三张表都在 `usage.md` 的「模型与音色」一节。
- **对话面送完音频必须补尾静音**（≥ `silence_duration_ms`，CLI 补 1.6s），否则 VAD 不判尾、整轮悬着。
- **下载 transcription_url 不带 `Authorization`**：结果是服务端生成的预签名地址（主机通常是 OSS），
  鉴权在 URL 签名里；且 OSS 预签名把 Content-Type 计入签名串，GET 多带一个头就是
  `SignatureDoesNotMatch`。这条边界由测试锁住：下载请求既没有 `Authorization`，任何头里也不许出现 Key。
- **模型名路由集中在 `ModelRouting`**（复刻 C++ SDK 的 `IsModelMatchWithDate` / `IsQwenAudioModelMatch`
  算法）：未在册的模型名一律原名下发（不因客户端判定而拒绝），新模型无需改 SDK 即可使用，
  只是收尾方式退回保守的 `FinishAndWait`。
- Realtime 一路偶发**服务端侧截断**：表现为该轮 `response.status=failed` 或收不到 `response.done`。
  这类信息经 `QwenResponseSummary.Status` / `FailureReason` 透出，SDK 侧无法补救，调用方应做重试。

## 构建与测试

```bash
dotnet build          # 一次产出 net8.0 与 net10.0 两份（-warnaserror 下零警告）
dotnet test           # 两个 TFM 各跑一遍，全离线
```

测试全部**离线**运行，不需要 API Key、不访问外网：协议层用自写的回环
WebSocket / HTTP 迷你服务器（`tests/DashScope.Tests/MiniWebSocketServer.cs`、`MiniHttpServer.cs`）
真实握手并按官方报文时序收发帧，组包与解析层直接调用 `InternalsVisibleTo` 暴露的内部方法逐字段核对。

| 测试文件 | 内容 |
|---|---|
| `ModelRoutingTests` | 模型名路由算法与能力族归属、族间互斥、Realtime 收尾方式判定 |
| `DefaultModelTests` | 各默认模型落在正确能力族上，默认音色与默认模型同线 |
| `PayloadTests` | 各客户端组包逐字段核对（run-task / Flash body / session.update / 鉴权与身份头） |
| `ParsingTests` | 识别结果、查询响应、结果文件、`response.done` 异常收尾原因四种落点的解析 |
| `ProtocolFlowTests` | 端到端时序：ASR/TTS/Qwen 事件序列、三种收尾方式、Stop/Cancel/Dispose 排列组合 |
| `HttpFlowTests` | 异步两段式（含下载不带鉴权）、Flash 同步与 SSE、本地名字守卫 |
| `QwenLiveTests` | Live 方言组包与回环端到端（`session.close` → `session.closed` 即本端断连） |

## 发布方式

源码在本仓库按版本打 tag（`vX.Y.Z`），包发布到 nuget.org；集成一律走
`dotnet add package DashScope.Audio`，离线场景见 usage.md 的本地源方式。
`scripts/release.sh` 仍保留在仓库里，用于给全空气隔离的内网客户产出离线交付三件套
（nupkg + 示例工程 + usage.md + SHA256SUMS），13 步硬门禁——只在需要它时用，普通集成不需要。
详见 `scripts/release.sh --help`。

包 id 的唯一来源是 csproj 的 `<PackageId>`（当前 `DashScope.Audio`，与 PHP/Ruby 端一样对齐
`dashscope` GitHub 组织口径）；`<AssemblyName>` 仍是 `DashScope`，所以改包名不动客户代码
（`using DashScope;` 照旧），从旧离线交付包 `Bailian.DashScope` 迁移只需改 `PackageReference` 一行。
脚本与 usage.md 都从 csproj 取值，不两处硬编码。

## 目录结构

```
src/DashScope/            SDK 库（net8.0 + net10.0，零第三方依赖）
  ModelRouting.cs         模型名族判定 + Realtime 收尾协议选择
  Internal/               WebSocket 传输、run-task 双工协议、Realtime 事件通道、JSON 工具
  Speech/                 实时识别 / 流式合成 / Sambert
  Qwen/                   实时对话 / 实时翻译 / Live 全双工会话
  Transcription/          录音文件转写（异步 + Flash）
samples/DashScope.Cli/    8 项能力示例命令 + models 清单
tests/DashScope.Tests/    离线单元测试 + 回环 WebSocket/HTTP 协议联调
usage.md                  客户侧接入说明（发布时填充版本/提交/日期）
scripts/release.sh        内网离线交付打包（可选，13 步门禁）
scripts/usage_samples.py  把 usage.md 里的样例真编译一遍
```

## License

Apache License 2.0 — 见 [LICENSE](LICENSE) 与 [NOTICE](NOTICE)。
