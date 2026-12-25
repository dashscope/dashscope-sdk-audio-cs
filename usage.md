# .NET SDK 接入说明

**版本 {{VERSION}}** ｜ 构建自提交 `{{COMMIT}}` ｜ {{DATE}}

本文介绍如何在 .NET 应用中集成大模型服务平台百炼的语音能力，包括实时语音识别、流式语音合成、录音文件转写、实时语音对话、全双工语音会话（Live）与实时翻译。SDK 为纯托管实现，直接通过 WebSocket 与 HTTPS 访问百炼服务，不依赖任何第三方库或原生库。

## 功能介绍

| 功能 | 类 | 通信方式 | 说明 |
| --- | --- | --- | --- |
| 实时语音识别 | `DashScope.Speech.FunAsrSpeechTranscriber` | WebSocket 全双工·任务协议 | 持续输入音频流，返回中间结果与最终结果 |
| 流式语音合成 | `DashScope.Speech.CosyVoiceSpeechSynthesizer` | WebSocket 全双工·任务协议 | 输入文本，流式返回音频 |
| Sambert 语音合成 | `DashScope.Speech.SambertSpeechSynthesizer` | WebSocket·任务协议（单发式） | 文本一次交完，流式返回音频；仅支持华北2（北京）地域 |
| 录音文件转写（异步） | `DashScope.Transcription.FunAsrFileTranscriber` | HTTPS 提交 + 轮询 | 长音频离线转写，支持说话人分离 |
| 录音文件转写（Flash） | `DashScope.Transcription.FunAsrFlashFileTranscriber` | HTTPS 单次调用 | 短音频一次提交获取结果，支持流式返回 |
| 实时语音对话 | `DashScope.Qwen.QwenRealtimeConversation` | WebSocket 全双工·会话事件协议 | 全双工语音对话，支持函数调用 |
| 全双工语音会话（Live） | `DashScope.Qwen.QwenLiveConversation` | WebSocket 全双工·Live 事件方言 | 前台语音问答 + 任务委派（qwen-audio-*-live） |
| 实时翻译 | `DashScope.Qwen.QwenLiveTranslator` | WebSocket 全双工·会话事件协议 | 实时音视频/语音翻译 |

上表中六类 WebSocket 能力里，除 Sambert 外**都是全双工**（同一条连接上收发同时进行，服务端可在你上行过程中随时下行），差别只在协议形态：

- **任务协议**（识别、合成）：`/api-ws/v1/inference` 上 `run-task` → `continue-task` → `finish-task`，
  模型名在报文 `payload.model`，一条连接服务一个任务。
- **任务协议·单发式**（Sambert）：同一条 `/api-ws/v1/inference` 与 `run-task`，但
  `header.streaming` 为 `out`：待合成文本在 `run-task` 的 `payload.input.text` 中一次性交完，
  没有 `continue-task` / `finish-task`，送完音频由服务端自行收尾。
- **会话事件协议**（对话、翻译）：`/api-ws/v1/realtime?model=…` 上的事件流
  （`session.update`、`input_audio_buffer.append`、`response.*`），模型名在 URL 参数，
  一条连接承载一个会话并跨多轮复用，无需逐轮重连。
- **Live 事件方言**（全双工语音会话）：同一 `/api-ws/v1/realtime` 端点，但事件词汇完全不同——
  收发音频走 `session.input_audio.append` / `session.output_audio.delta`，收尾 `session.close`（回执
  `session.closed`）。与会话事件协议互不通用，两面的模型名由 SDK 本地双向拦截。

**说明** 本 SDK 仅实现百炼（DashScope）协议，不支持本地音频编解码、唤醒/VAD/AEC 等端侧能力，也不包含日志埋点与设备标识。

## 适用范围

| 项 | 支持情况 |
| --- | --- |
| 目标框架 | `net8.0`、`net10.0` |
| 运行时 | .NET 8 或 .NET 10。仅使用跨平台基础类库，不含平台专属 API 与原生依赖 |
| 第三方依赖 | 无。仅使用 .NET 基础类库（`ClientWebSocket`、`HttpClient`、`System.Text.Json`） |
| 传递依赖 | 无。NuGet 依赖组为空，升级 SDK 不会引入其他包 |

## 包内容

SDK 源码托管在 GitHub 仓库 [dashscope/dashscope-sdk-audio-cs](https://github.com/dashscope/dashscope-sdk-audio-cs)，NuGet 包由该仓库构建发布，内容只有一份托管程序集与文档文件：

```
{{PACKAGE_ID}}.{{VERSION}}.nupkg
├── lib/net8.0/{{ASSEMBLY}}.dll   +  {{ASSEMBLY}}.xml    net8.0（LTS）程序集与 XML 文档注释
├── lib/net10.0/{{ASSEMBLY}}.dll  +  {{ASSEMBLY}}.xml    net10.0 程序集与 XML 文档注释
└── 依赖组为空：纯 BCL 实现，无任何传递依赖
```

包 id 与程序集名是两件事：**包 id 为 `{{PACKAGE_ID}}`**（对齐 `dashscope` GitHub 组织口径，仓库为 [dashscope/dashscope-sdk-audio-cs](https://github.com/dashscope/dashscope-sdk-audio-cs)），程序集名与命名空间仍为 `DashScope`，因此 `using DashScope;` 等代码不受包名影响；从旧离线交付包 `Bailian.DashScope` 升级只需改 `PackageReference` 一行。

程序集针对 `net8.0` 与 `net10.0` 两个目标框架分别编译，NuGet 按消费方 TFM 自动选择。示例 CLI 在仓库的 `samples/DashScope.Cli`（8 项能力全覆盖），可直接克隆运行。

## 快速开始

### 前提条件

1. 在百炼控制台创建 AccessKey 并获取 API Key。
2. 将 API Key 配置到环境变量 `DASHSCOPE_API_KEY`。
3. 准备一段待识别或待合成的音频。示例默认使用 16 kHz、单声道、16 bit 小端 PCM。

### 方式一：NuGet 在线安装（推荐）

```bash
dotnet add package {{PACKAGE_ID}} --version {{VERSION}}
```

**说明** 若本地缓存 `~/.nuget/packages/{{PACKAGE_ID_LOWER}}/{{VERSION}}/` 中已存在同版本号的旧包（早期离线交付验证留下的居多），NuGet 不会重新解包。需要重新验证时请更换版本目录，或使用 `NUGET_PACKAGES=<新目录>` 指定干净的缓存目录。

### 方式二：内网 / 离线环境——nupkg 挂本地源

在联网机器从 nuget.org 下载 `{{PACKAGE_ID}}.{{VERSION}}.nupkg`，拷贝到目标环境的某个目录（如 `/path/to/pkgdir`），把该目录作为本地 NuGet 源：

```bash
dotnet nuget add source /path/to/pkgdir --name dashscope-local
dotnet add package {{PACKAGE_ID}} --version {{VERSION}}
```

或在工程目录放置 `nuget.config`：

```xml
<configuration>
  <packageSources>
    <add key="dashscope-local" value="/path/to/pkgdir" />
  </packageSources>
</configuration>
```

### 方式三：源码集成

克隆本仓库，直接引用 `src/DashScope/DashScope.csproj`（多目标、纯 BCL 单工程，无任何额外依赖）：

```xml
<ItemGroup>
  <ProjectReference Include="/path/to/dashscope-sdk-audio-cs/src/DashScope/DashScope.csproj" />
</ItemGroup>
```

也可在仓库内 `dotnet build -c Release` 后用 `<Reference>` + `<HintPath>` 指向 `src/DashScope/bin/Release/net8.0/{{ASSEMBLY}}.dll`；将同名 `{{ASSEMBLY}}.xml` 与该 dll 放在同一目录即可保留 IntelliSense 注释。

**说明** 若目标框架同时包含 `net8.0` 与 `net10.0`，NuGet 会按目标框架自动选择 `lib/net8.0` 或 `lib/net10.0` 下的程序集。

### 配置 API Key

优先级：**显式设置 `Options.ApiKey` → 读取环境变量 `DASHSCOPE_API_KEY`**。

```bash
export DASHSCOPE_API_KEY=sk-xxxxxxxx     # 推荐，避免写进源码/配置
```

```csharp
var options = new FunAsrTranscriberOptions
{
    ApiKey = "sk-xxxxxxxx",   // 不设置则读环境变量
    WorkspaceId = null,       // 多工作空间时填写，会转成 X-DashScope-WorkSpace 头
};
```

SDK 在每个请求中下发 `x-dashscope-sdk-client: csharp-sdk/{{VERSION}}/audio` 与 `User-Agent`，便于服务端侧定位 SDK 与版本。

**注意** API Key 具备账号级调用权限，请勿写入客户端源码、安装包或移动端配置。在客户端应用中保护 API Key 的方式参见「在客户端应用中保护 API Key」。

### 访问地址

各能力的默认访问地址如下。使用业务空间隔离或专有网络时，请将 `Url` 配置为对应的业务空间域名（形如 `https://{WorkspaceId}.cn-beijing.maas.aliyuncs.com/...`），SDK 不会根据 `WorkspaceId` 自动改写主机名：

| 功能 | 默认地址 | 模型名位置 |
| --- | --- | --- |
| 实时语音识别、流式语音合成 | `wss://dashscope.aliyuncs.com/api-ws/v1/inference` | 请求报文 `payload.model` |
| 实时语音对话、实时翻译、Live 全双工语音会话 | `wss://dashscope.aliyuncs.com/api-ws/v1/realtime` | URL 参数 `model` |
| 录音文件转写（异步） | `https://dashscope.aliyuncs.com/api/v1/services/audio/asr/transcription` | 请求体 `model` |
| 录音文件转写（Flash） | `https://dashscope.aliyuncs.com/api/v1/services/aigc/multimodal-generation/generation` | 请求体 `model` |

**说明** 录音文件转写的任务查询与取消地址由提交地址的同主机名推导为 `/api/v1/tasks/{task_id}`，无需单独配置。转写结果文件 `transcription_url` 为服务端生成的预签名地址，其主机不属于百炼网关，因此下载时不发送 `Authorization` 头。

## 功能使用

### 实时语音识别

持续输入音频流并返回转写文本，适用于语音输入、会议记录和实时字幕等场景。

```csharp
using DashScope.Speech;

await using var asr = new FunAsrSpeechTranscriber(new FunAsrTranscriberOptions
{
    Model = "qwen-audio-3.1-asr-flash-streaming",   // 不传即默认值
    SampleRate = 16000,
    IntermediateResultEnabled = true,               // 用 -message 时必须显式给 true
});

asr.TranscriberStarted += (_, _) => Console.WriteLine("已就绪");
asr.PartialResult      += (_, e) => Console.Write($"\r[e{e.Sentence.SentenceId}] {e.Sentence.Text}");
asr.SentenceEnd        += (_, e) => Console.WriteLine($"\n[定稿] {e.Sentence.Text}");
asr.Completed          += (_, e) => Console.WriteLine($"用量 {e.UsageDurationSeconds}s");
asr.Failed             += (_, e) => Console.WriteLine($"失败 Code={e.Code} ServerCode={e.ServerErrorCode} {e.ServerErrorMessage}");

await asr.StartAsync();
for (int off = 0; off < pcm.Length; off += 640)          // 20ms = 16000*2*0.02
{
    await asr.SendAudioAsync(pcm.AsMemory(off, Math.Min(640, pcm.Length - off)));
    await Task.Delay(20);                                 // 贴近实时节奏，过快会被服务端丢弃
}
await asr.StopAsync();                                    // 触发收尾并等 task-finished
```

一次性提交整个音频流：

```csharp
IReadOnlyList<RecognitionSentence> sentences;
await using (var fs = File.OpenRead("audio.pcm"))
    sentences = await asr.TranscribePcmStreamAsync(fs, frameMilliseconds: 20);
```

常用可调项：`MaxSentenceSilence`（断句静音阈值，毫秒）、`IntermediateResultEnabled`（是否返回中间结果）、`LanguageHints`（语种提示）、`Vocabulary` 与 `VocabularyId`（热词）、`KeepDialect`（保留方言表达）、`DisfluencyRemovalEnabled`（文本润色）、`SemanticPunctuationEnabled`（语义断句）、`SpeechNoiseThreshold`（语音与噪音判定阈值）、`SpecialWordFilter`（敏感词过滤）、`StartTimeout` / `StopTimeout` / `ConnectTimeout`（超时）。

**说明** `IntermediateResultEnabled` 不设置时由服务端按模型默认行为处理。`qwen-audio-3.1-asr-flash-message` 默认仅返回最终结果，需要实时预览时请显式置为 `true`。

### 流式语音合成

输入文本，流式返回音频，适用于语音助手、有声读物和播报等场景。

```csharp
using DashScope.Speech;

var synthesizer = new CosyVoiceSpeechSynthesizer(new CosyVoiceSynthesizerOptions
{
    Model = "qwen-audio-3.1-tts-flash",   // 音色需与模型同代际，参见「模型与音色」
    Voice = "longanfengyue_v3.1",         // 3.1 线的音色需带 _v3.1 后缀
    SampleRate = 16000,                   // 需为音频实际采样率：16000 / 22050 / 24000 / 48000
    Format = "pcm",                       // pcm / mp3 / wav / opus
    Rate = 1.0,                           // double?  语速
    Volume = 60,                          // int?
});
var pcm = await synthesizer.SynthesizeAsync(["今天天气不错。", "适合出门走走。"]);
if (synthesizer.Usage is { } u)          // 计费回执：StopAsync / SynthesizeAsync 返回后可用
    Console.WriteLine(u);                // qwen-audio 线打印如「字符 26，token 14+32=46」
```

**计费口径** `qwen-audio-*-tts-*`（3.0 与 3.1 线）按 **token** 计费：task-finished 回执的 usage
携带 `input_tokens / output_tokens / total_tokens`（附带 `characters` 计数）；
`cosyvoice-*` 与 Sambert 按字符计费，回执只有 `characters`。
SDK 在 `Usage` 属性透出完整回执（qwen-audio 线的 `BilledCharacters` / 字符数只是附带计数，账单请看 `Usage.TotalTokens`）。

边合成边播放（首包延迟敏感场景）：

```csharp
await foreach (var chunk in synthesizer.StreamAudioAsync(segments, sendInterval: TimeSpan.FromMilliseconds(50)))
    player.Feed(chunk.Span);       // chunk 是 ReadOnlyMemory<byte>，无需拷贝
```

需要自行控制文本节奏时改用事件模型：`StartAsync()` → `SendTextAsync(text)` → `StopAsync()`，配合 `AudioReceived`（`ReadOnlyMemory<byte>`，取 `.Span` 免拷贝）、`SentenceProgress`（`OriginalText`、`NormalizedText`、`BilledCharacters` 计费字符数）与 `SynthesisStarted` / `SynthesisCompleted` 事件。

**说明** 合成 `pcm` 与 `wav` 时首帧包含文件头，其余帧为裸数据；`mp3` 与 `opus` 需按流式方式播放。SDK 不含本地解码能力。

### Sambert 语音合成

Sambert 系列语音合成为单发式：待合成文本一次性上行，随后流式返回音频。发音人就是模型名本身（如 `sambert-zhichu-v1`），协议里没有 voice 参数；仅支持华北2（北京）地域。

```csharp
using DashScope.Speech;

var wav = await new SambertSpeechSynthesizer(new SambertSynthesizerOptions
{
    Model = "sambert-zhichu-v1",      // 发音人 = 模型名，无 Voice 参数
    SampleRate = 48000,               // 48k 发音人给 48000，其余给 16000
    Format = "wav",                   // wav（默认）/ pcm / mp3
}).SynthesizeAsync("白日依山尽，黄河入海流。");
```

首包延迟敏感的场景边收边播，并带上字级时间戳：

```csharp
await using var tts = new SambertSpeechSynthesizer(new SambertSynthesizerOptions
{
    Model = "sambert-zhijia-v1",
    WordTimestampEnabled = true,      // 字级时间戳；再开 PhonemeTimestampEnabled 可出音素级
});
tts.SentenceTimestamps += (_, e) =>
    Console.WriteLine($"{e.BeginTimeMs}-{e.EndTimeMs}ms，计费 {e.BilledCharacters} 字符");
await foreach (var chunk in tts.StreamAudioAsync("今天天气不错。"))
    player.Feed(chunk.Span);          // chunk 是 ReadOnlyMemory<byte>，无需拷贝
```

**说明** Sambert 不支持流式追加文本：一个实例一个任务，再合成一段请新建实例。把 `sambert-*` 传给 `CosyVoiceSpeechSynthesizer` 会被服务端回 `InvalidParameter: Request text is invalid!`。

**计费** Sambert 按字符计费：收尾后 `Usage.Characters` 为整段合计；时间戳事件里的 `BilledCharacters` 是同一口径的累计值。

### 录音文件转写（异步）

提交公网可访问的音频地址，服务端异步处理，任务完成后下载并解析转写结果。适用于会议记录、通话分析和内容生产等长音频场景，支持说话人分离。

```csharp
using DashScope.Transcription;

using var ft = new FunAsrFileTranscriber(new FileTranscriberOptions
{
    PollInterval = TimeSpan.FromSeconds(2),
    CompletionTimeout = TimeSpan.FromMinutes(10),
});

var outputs = await ft.TranscribeAsync(new FileTranscriptionRequest
{
    Model = "qwen-audio-3.1-asr-flash-filetrans",  // 不传即默认值；其他可选模型见「支持的模型」
    FileUrls = ["https://dashscope.oss-cn-beijing.aliyuncs.com/samples/audio/paraformer/hello_world_female2.wav"],
    DiarizationEnabled = true,     // 说话人分离
    SpeakerCount = 2,              // 可选：已知人数
    ChannelId = [0],
}, new Progress<FileTranscriptionResult>(r => Console.WriteLine($"[{r.TaskStatus}] {r.TaskId}")));

foreach (var output in outputs)
    foreach (var sentence in output.Transcription.Transcripts.SelectMany(c => c.Sentences))
        Console.WriteLine($"[说话人 {sentence.SpeakerId}] {sentence.BeginTimeMs}-{sentence.EndTimeMs}ms {sentence.Text}");
```

如需自行控制生命周期，可分步调用：`SubmitAsync` → `QueryAsync` / `WaitForCompletionAsync` → `DownloadTranscriptionAsync(transcriptionUrl)`，取消任务使用 `CancelTaskAsync(taskId)`。

### 录音文件转写（Flash）

单次同步调用获取转写结果，适用于短音频和需要即时返回的场景。支持传入公网地址、Data URI 或本地文件；本地裸 `pcm`/`wav` 文件必须显式指定采样率。

```csharp
using DashScope.Transcription;

using var flash = new FunAsrFlashFileTranscriber(new FlashFileTranscriberOptions());

var result = await flash.TranscribeAsync(new FlashTranscriptionRequest
{
    Model = "qwen-audio-3.1-asr-flash",
    Audio = "audio.pcm",           // 本地路径或 http(s) URL
    Format = "pcm",
    SampleRate = 16000,            // 裸 pcm 必须给采样率，否则服务端报 DECODE_ERROR
});

Console.WriteLine($"{result.Text}  用量 {result.UsageDurationSeconds}s");
```

以流式方式获取中间结果（SSE）：

```csharp
await foreach (var part in flash.TranscribeStreamingAsync(request))
    Console.WriteLine(part.Sentence?.SentenceEnd == true
        ? $"[定稿] {part.Text}"
        : $"[中间] {part.Text}");
```

携带上下文（多轮对话或专有词提示）时设置 `Context`。

### 实时语音对话

全双工语音对话，支持服务端语音活动检测与手动提交两种交互方式，支持函数调用与视觉输入。

```csharp
using DashScope.Qwen;

await using var chat = new QwenRealtimeConversation(new QwenRealtimeConversationOptions
{
    Model = "qwen-audio-3.1-realtime-plus",   // 或同代际 qwen-audio-3.1-realtime-flash；其他代际见「支持的模型」
    Voice = "longanfengyue_v3.1",             // 显式给音色，理由见下方说明
    Instructions = "你是一位简洁的中文助手。",
    Modalities = ["text", "audio"],
    TurnDetectionMode = QwenTurnDetectionMode.ServerVad,   // ServerVad | SmartTurn | PushToTalk
});

chat.SessionReady            += (_, sessionId) => Console.WriteLine($"会话 {sessionId}");
chat.UserSpeechStarted       += (_, _) => Console.WriteLine("[用户开始说话]");
chat.UserSpeechStopped       += (_, _) => Console.WriteLine("[用户说完]");
chat.UserTranscriptUpdated   += (_, e) => Console.Write($"\r{e.Text}");
chat.AssistantTextDelta      += (_, e) => Console.Write(e.Delta);
chat.AssistantTextCompleted  += (_, e) => Console.WriteLine($"\n[助手·定稿] {e.Text}");
chat.AssistantAudioChunk     += (_, e) => player.Feed(e.Pcm);        // Pcm 为 byte[]（下行 24k）
chat.FunctionCallReceived    += async (_, e) =>
{
    // e.Name 是函数名，e.ArgumentsJson 是模型给的入参 JSON
    // 算完必须把结果回传，否则本轮不会结束
    var result = JsonSerializer.Serialize(new { weather = "晴" });
    await chat.SendFunctionCallOutputAsync(e.CallId, result);
};
var turnDone = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

chat.ResponseCompleted += (_, s) =>
{
    Console.WriteLine($"[本轮结束 status={s.Status} tokens={s.TotalTokens}" +
        (s.FailureReason is null ? "" : $" 原因: {s.FailureReason}"));
    turnDone.TrySetResult(s.Status == "completed");
};
chat.ErrorOccurred += (_, e) =>
{
    Console.WriteLine($"错误 Code={e.Code} {e.ServerErrorMessage}");
    turnDone.TrySetResult(false);   // 出错也要放行，否则下面白等满超时
};

await chat.ConnectAsync();
await chat.AppendAudioAsync(pcm);           // 可反复调用，持续推流

// 收尾前必须先等本轮应答出完，否则音频会被自己截断（见下方两条硬规则）
using var grace = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(60));
try { await turnDone.Task.WaitAsync(grace.Token); }
catch (System.OperationCanceledException) { /* 超时：照样收尾，本轮音频不完整 */ }
await chat.FinishAsync();                   // 收尾（按模型族自动选择策略，参见「收尾与取消」）
```

**说明** 对话与翻译使用独立的音色表，与语音合成线的音色不通用。`QwenRealtimeConversationOptions.Voice` 未设置时由服务端选择默认音色，部分模型的默认音色不可用于音频输出，此时请显式指定音色。参见「模型与音色」。

### 全双工语音会话（Live）

`qwen-audio-*-live`（现网入口 `qwen-audio-3.1-live`）专用方言：与会话事件协议同一 realtime 端点，但 `session.input_audio.append` 上行、`session.close` 收尾。`session.update` 必须携带前台模型与任务委派，缺一服务端直接拒绝；按**会话秒**计费（连接后即计，不足 3 秒按 3 秒）。

```csharp
using System.Text;
using DashScope.Qwen;

await using var live = new QwenLiveConversation(new QwenLiveConversationOptions
{
    Model = "qwen-audio-3.1-live",                      // 入口模型，经 URL query 下发
    FrontModel = "qwen-audio-4.0-realtime-preview",     // 换 3.1-realtime-flash 必须改 ServerVad + _v3.1 音色
    Voice = "yunshu",                                   // 音色跟前台模型走，跨线报 Unsupported voice
    Delegation = QwenLiveDelegationMode.Client,         // None 实测模型永不开口；Responses 需 ResponsesModel
});
var answer = new StringBuilder();
live.UserTranscriptDelta += (_, e) => Console.Write($"\r[我] {e.Text}");      // 用户语音转写（增量）
live.AssistantTextDelta  += (_, e) => { answer.Append(e.Text); Console.Write($"\r[答] {answer}"); };
using var outAudio = File.Create("response_24k.pcm");
live.AssistantAudioChunk += (_, e) => outAudio.Write(e.Pcm);                  // 前台语音：24k 单声道 16bit

await live.ConnectAsync();                              // 建连 + session.update（必带前台模型与 delegation）
for (int off = 0; off < pcm.Length; off += 1280)        // 40ms/帧 = 1280 字节（16k 单声道 16bit）
{
    await live.AppendAudioAsync(pcm.AsMemory(off, Math.Min(1280, pcm.Length - off)));
    await Task.Delay(40);                                // duplex 会话须持续喂帧维持时间线
}
var silence = new byte[1280];
for (int i = 0; i < 25; i++)                             // 尾部补 ~1s 静音帮助判尾
{
    await live.AppendAudioAsync(silence);
    await Task.Delay(40);
}
await Task.Delay(30_000);                               // 回复流式返回：字幕停止增长后再收尾，早关会掐断本轮
await live.FinishAsync();                               // session.close → session.closed（最终计费秒在回执里）
Console.WriteLine($"\n计费 {live.Usage?.Seconds}s（按会话秒，最少 3s）");
```

要点（均为 2026-11-24 真机实测）：

- 前台模型二选一：`qwen-audio-4.0-realtime-preview` 配 `Duplex`（默认组合）；
  `qwen-audio-3.1-realtime-flash` 只支持 `ServerVad`（发 duplex 报「不支持该轮次模式」），
  `ServerVad` 不给 `VadSilenceMs` 时落回 800ms。
- `Delegation` 三态：`Client` 交应用执行——`DelegationCreated` 收任务，
  `SendThinkingAsync` / `SendInstructionAsync` / `SendCommentaryAsync` 回传进度、追问与结果；
  `Responses` 交后台模型执行（`ResponsesModel` 必填，如 `qwen4-max`），后台事件从
  `BackendEvent` 读，后台 token 账单在内层 `response.completed` 的 usage 里；
  `None` 会话能建、输入能转写但**模型永不开口**，仅调试用。
- 前台函数调用从 `FunctionCall` 事件读取（`session.event` 内层 `item.type=function_call`），
  结果用 `SendFunctionCallOutputAsync` 经 `session.item.create` 回传。
- `MuteInputAsync` / `UnmuteInputAsync` 临时静音上行；`SendUserTextAsync` 的用户文本项服务端
  接受但**不触发前台语音回复**——要听回答请上行音频。
- `FinishAsync` 发 `session.close` 并等 `session.closed`；实测服务端发完该帧不会及时关 TCP，
  通道收到回执即本端主动断连。`AbortAsync()` 立即断开，不等定稿。
- 官方文档口径：该能力建议业务空间专属域名（`{WorkspaceId}.cn-beijing.maas.aliyuncs.com`）；
  通用域名默认空间真机验证亦可。

### 实时翻译

实时翻译音频并返回译文文本与译文语音。

```csharp
await using var tr = new QwenLiveTranslator(new QwenLiveTranslateOptions
{
    Model = "qwen3.5-livetranslate-flash-realtime",
    SourceLanguage = "zh",
    TargetLanguage = "en",
    SampleRate = 16000,
});

tr.SourceTranscriptUpdated  += (_, e) => Console.Write($"\r原文: {e.Text}");
tr.SourceTranscriptCompleted += (_, e) => Console.WriteLine($"\n[原文定稿] {e.Text}");
tr.TranslationTextDelta     += (_, e) => Console.Write(e.Delta);
tr.TranslationCompleted     += (_, e) => Console.WriteLine($"\n[译文定稿] {e.Text}");
tr.TranslatedAudioChunk     += (_, e) => player.Feed(e.Pcm);         // Pcm 为 byte[]
tr.ResponseCompleted        += (_, s) => Console.WriteLine($"[本轮结束 status={s.Status}]");

await tr.ConnectAsync();
await tr.AppendAudioAsync(pcm);
await tr.FinishAsync();
```

`AppendImageAsync(imageBase64)` 可叠加视觉输入；`CorpusPhrases` 注入术语短语；`SkipSameLanguageText` / `SkipSameLanguageAudio` 用于抑制同语言的重复输出。

### 收尾与取消

各能力的收尾语义不同，调用时请遵循以下约定。

实时语音识别与流式语音合成提供 `StopAsync()`（正常收尾）与 `CancelAsync()`（立即终止）：

| 调用序列 | 行为 |
| --- | --- |
| `StopAsync()` 后 `CancelAsync()` | 均正常返回。`CancelAsync()` 幂等，不重复产生事件 |
| `StopAsync()` 后再次 `StopAsync()` | 第二次不再发送收尾指令，直接复用同一次任务结果返回；终态事件不再触发一次 |
| `StopAsync()` 未完成时并发 `CancelAsync()` | `StopAsync()` 抛出 `240069`，`ServerErrorMessage` 为「任务已取消。」 |
| `CancelAsync()` 后 `StopAsync()` | 抛出 `240014`，表示连接已关闭 |
| 未调用 `StopAsync()` 直接释放 | 抛出 `240069`，`ServerErrorMessage` 为「连接已由本端关闭（StopAsync 未完成）」 |

**说明** 不建议并发调用 `StopAsync()` 与 `CancelAsync()`。超时控制与用户主动取消同时作用于同一实例时，`StopAsync()` 会收到上述异常，该异常表示调用方主动终止，而非服务端故障。

实时语音对话、实时翻译与 Live 全双工语音会话提供 `FinishAsync()`，重复调用直接返回。收尾协议存在服务端差异，SDK 按模型族自动选择：

| 模型族 | 收尾方式 | 服务端行为 |
| --- | --- | --- |
| `qwen-audio-*-realtime` | 发送 `session.finish` 后断开 | 接受该指令但不返回 `session.finished` |
| `qwen3.x omni-*-realtime` | 仅关闭连接 | 发送 `session.finish` 会返回参数非法 |
| 其他（含 `livetranslate`） | 发送并等待 `session.finished` | 正常返回结束回执 |
| `qwen-audio-*-live`（Live） | 发送 `session.close` 并等待 `session.closed` | 回执携带最终计费秒数；服务端发完该帧**不会及时关 TCP**，SDK 收到回执即本端主动断连 |

Live 面的收尾恒为「发 `session.close` 等回执」，不随 `GetRealtimeFinishMode` 分流；`Options.FinishMode` 仍可覆盖。实际生效值从只读属性 `FinishMode` 读取。

Sambert 语音合成由服务端驱动收尾：协议没有 finish 指令，`SynthesizeAsync` / `StreamAudioAsync` 在音频收完后自然返回；需要显式等待 `task-finished` 时调用 `WaitFinishedAsync()`。`CancelAsync()` 立即断连，语义与流式语音合成一致。

**注意** 对话与翻译场景请在**本轮应答结束后**再调用 `FinishAsync()`。`session.finish` 一经发出，服务端即停止下发本轮剩余数据，此时未接收完的应答音频会被丢弃（表现为下行数据长度不足），该情况不属于网络或 SDK 问题。示例工程以 `--wait-response`（默认 60 秒）等待本轮完成，超时值设为 0 表示不等待。Live 面同理：duplex 回复是流式的，字幕停止增长后再 `session.close`，提前收尾会掐断本轮。

## 支持的模型

下表列出本 SDK 已验证可用的模型。模型的新增、快照更新与下线以百炼控制台的模型列表为准。完整清单可从示例工程现取（`★` 为对应功能的默认模型）：

```bash
dotnet run --project samples/DashScope.Cli -- models             # 八个功能已验证可用的模型，★ = 默认值
dotnet run --project samples/DashScope.Cli -- models --face asr  # 只看一面
dotnet run --project samples/DashScope.Cli -- models --face tts --names-only
                                                         # 一行一个模型名，给脚本消费
```

| 功能 | 稳定版 | 最新快照版 | 说明 |
| --- | --- | --- | --- |
| 实时语音识别 | `qwen-audio-3.1-asr-flash-streaming` ★、`qwen-audio-3.1-asr-flash-message`、`qwen-audio-3.0-asr-flash-streaming`、`fun-asr-realtime`、`fun-asr-flash-8k-realtime`、`paraformer-realtime-v2`、`paraformer-realtime-8k-v2` | `fun-asr-realtime-2026-02-28`、`fun-asr-flash-8k-realtime-2026-01-28` | `*-streaming` 返回中间结果与最终结果；`*-message` 默认仅返回最终结果 |
| 流式语音合成 | `qwen-audio-3.1-tts-flash` ★、`qwen-audio-3.1-tts-plus`、`qwen-audio-3.1-tts-next`、`qwen-audio-3.0-tts-flash`、`qwen-audio-3.0-tts-plus`、`cosyvoice-v3-flash`、`cosyvoice-v3-plus`、`cosyvoice-v2` | — | `qwen-audio-*-tts-*` 按 token 计费（回执 `Usage`），`cosyvoice-*` 按字符计费；`qwen-audio-3.1-tts-next` 为音频生成模型，参见「使用限制」 |
| Sambert 语音合成 | `sambert-zhichu-v1` ★、`sambert-zhinan-v1`、`sambert-zhijia-v1`、`sambert-zhihao-v1`、`sambert-zhishu-v1`、`sambert-zhimiao-emo-v1`、`sambert-beth-v1`、`sambert-brian-v1` | — | 发音人 = 模型名，无 voice 参数；平台在册 43 个 `sambert-*-v1` 同一形态，本表为逐条验证过的代表 |
| 录音文件转写（异步） | `qwen-audio-3.1-asr-flash-filetrans` ★、`qwen-audio-3.0-asr-flash-filetrans`、`fun-asr`、`paraformer-v2`、`paraformer-8k-v2` | — | `fun-asr-mtl` 系列已停止服务 |
| 录音文件转写（Flash） | `qwen-audio-3.1-asr-flash` ★、`qwen-audio-3.0-asr-flash` | `fun-asr-flash-2026-06-15` | — |
| 实时语音对话 | `qwen-audio-3.1-realtime-plus` ★、`qwen-audio-3.1-realtime-flash`、`qwen-audio-3.0-realtime-plus`、`qwen-audio-3.0-realtime-flash`、`qwen3.5-omni-plus-realtime`、`qwen3.5-omni-flash-realtime`、`qwen3.8-omni-flash-realtime` | `qwen3.5-omni-plus-realtime-2026-03-15`、`qwen3-omni-flash-realtime-2025-09-15` | `qwen3.8-omni-flash-realtime` 需显式指定音色；`qwen3-omni-flash-realtime-2025-09-15` 需改用按住说话模式才能出应答 |
| 全双工语音会话（Live） | `qwen-audio-3.1-live` ★ | — | 前台模型二选一：`qwen-audio-4.0-realtime-preview`+duplex / `qwen-audio-3.1-realtime-flash`+server_vad；按会话秒计费（最少 3 秒）；`qwen-audio-4.0-live`、`qwen-audio-3.0-live`、裸 `qwen-audio-live` 均无 URL 入口（握手即被关） |
| 实时翻译 | `qwen3.5-livetranslate-flash-realtime` ★、`qwen3.8-livetranslate-flash-realtime` | `qwen3.5-livetranslate-flash-realtime-2026-05-19` | `qwen3.8` 需显式指定音色 |

**说明** 模型名是否带日期后缀取决于该模型是否发布快照，不能一概而论。早期快照（如 `fun-asr-realtime-2025-11-07`）可能已停止服务，调用前请以控制台模型列表为准。

**已知不可用的名字（真机实测，不要往上演）**

| 能力面 | 名字 | 真机行为 |
| --- | --- | --- |
| 实时语音识别 | `qwen-audio-3.1-asr-realtime` | 看似存在但不可用：服务端回 `Model not exist.` |
| 实时语音识别 | `qwen-audio-3.0-asr-flash-message` | 服务端无此名（`-message` 形态只有 3.1 有） |
| 流式语音合成 | `cosyvoice-v3.5-flash` / `cosyvoice-v3.5-plus` | 只接受声音克隆/设计得到的音色 id，系统音色一律 `Engine error [418]`（8 个候选实测全拒） |
| 流式语音合成 | `qwen3-tts-flash` / `qwen3-tts-flash-realtime` | 不走这套 run-task 合成协议（前者 `ModelNotFound`，后者 `Invalid message`） |
| 文件转写 | `qwen3-asr-flash-filetrans` / `qwen3-asr-flash` | 平台在册但报文形态不同，不是本 SDK 两个客户端的形态 |
| 实时语音对话 | `qwen-audio-3.0-realtime`（不带 `-plus`/`-flash`） | 不是可用的服务端模型名，建连后即被断开 |
| 全双工语音会话（Live） | `qwen-audio-4.0-live`、`qwen-audio-3.0-live`、裸 `qwen-audio-live` | URL 无此名：握手即被关（live 入口现仅 3.1） |
| 实时翻译 | `qwen3-livetranslate-flash-realtime` | 2026-10-10 起下线：建会话成功、推流即被关，译文 0 字节 |
| 实时翻译 | `qwen-audio-3.1-livetranslate-flash-realtime` | 看似存在但不可用：建会话成功，一推音频就被服务端关闭（`240069`） |

逐条带判定依据的完整清单以 `dashscope models` 现取为准（✗ 行即已知不可用；
`fun-audiochat` 之类是 C++ SDK 的内部枚举名，不是服务端模型名）。

## 使用限制

**音频要求**

| 项 | 要求 |
| --- | --- |
| 声道 | 建议单声道。SDK 不校验声道数，双声道上行实测不会被拒绝（只有一轨有声也能识别），但多轨混音结果不做保证 |
| 帧长 | 每帧 20 ms（16 kHz/16 bit PCM 为 640 字节）。可以快于实时节奏发送，但长音频要相应放大 `StopTimeout`，否则收尾会等待超时 |
| 采样率 | 需与音频实际采样率一致。服务端不校验该值：音频与声明值不一致时不会报错，但可能丢失句首内容或降低准确率 |
| 常见取值 | 16 kHz（通用）；8 kHz（电话音频，选用带 `8k` 的模型） |

**各功能的采样率**

| 模型 | 采样率 |
| --- | --- |
| `qwen-audio-3.1-asr-flash-message` | 16 kHz |
| `fun-asr-flash-8k-realtime`、`paraformer-realtime-8k-v2` | 8 kHz |
| 其他实时语音识别模型 | 按音频实际采样率设置，支持 8 kHz、16 kHz、24 kHz、48 kHz |

**其他限制**

- `qwen-audio-3.1-tts-next` 为音频生成模型：生成脚本通过 `parameters.text_prompt` 传入（`ExtraParametersJson` 即可携带），`input.text` 仍需非空；单次生成时长可能明显长于普通语音合成，请调大 `StopTimeout`。该模型可能不返回任务结束回执，此时以已接收的音频数据为准。
  该型号服务端不可靠：累计 20 次调用中 8 次返回音频，其余均为 `InternalError`（`Remote cancelled grpc stream`）且零字节输出；必须带重试，稳定性敏感的功能请勿依赖。

    音频生成示例：

    ```csharp
    await new CosyVoiceSpeechSynthesizer(new CosyVoiceSynthesizerOptions
    {
        Model = "qwen-audio-3.1-tts-next",
        Format = "pcm",
        SampleRate = 48000,
        StopTimeout = TimeSpan.FromSeconds(180),   // 生成整段声景比合成一句话慢得多
        ExtraParametersJson = """{"text_prompt":"雨夜，窗外细雨声，一段缓慢的钢琴独奏进入。"}""",
    }).SynthesizeAsync(["场景音。"]);
    ```

- `cosyvoice-v3.5-flash`、`cosyvoice-v3.5-plus` 仅支持声音克隆或声音设计生成的音色 ID，不支持系统音色。
- `qwen-audio-*-live` 按**会话秒**计费（连接后即计，不足 3 秒按 3 秒）：`QwenLiveConversation.Usage.Seconds` 约每 5s 随 `session.usage.updated` 刷新、`session.closed` 定稿；token 账单仅出现在 responses 委派的后台事件内层。上行 16 kHz、下行 24 kHz 单声道 PCM16LE，均无 WAV 头。
- 合成计费分两口径：`qwen-audio-*-tts-*` 按 token（回执 `Usage` 含 `InputTokens/OutputTokens/TotalTokens`），`cosyvoice-*` 与 Sambert 按字符（`Usage.Characters`）。账单核对请按对应口径取数。

- 录音文件转写（异步）的音频需可通过公网 URL 访问。录音文件转写（Flash）支持公网 URL、Data URI 与本地文件三种输入，本地文件会转为 Data URI 随请求体提交，较大文件请优先使用公网地址。

## 模型与音色

语音合成的音色按模型代际独立成表，跨代际使用会返回错误。SDK 不校验 `Model` 与 `Voice` 的组合，请按下表示例配对：

| 模型 | 可用音色 | 不可用音色 |
| --- | --- | --- |
| `qwen-audio-3.1-tts-flash`、`qwen-audio-3.1-tts-plus` | 带 `_v3.1` 后缀，如 `longanfengyue_v3.1`、`longanlingxin_v3.1` | 不带后缀的音色 |
| `qwen-audio-3.0-tts-flash` | `longanfengyue` | `longanlingxin` |
| `qwen-audio-3.0-tts-plus` | `longanlingxin` | `longanfengyue` |
| `cosyvoice-v3-flash` | `longanhuan_v3`、`longanyang` | 后缀版本不匹配的音色 |
| `cosyvoice-v3-plus` | `longanyang` | `longanhuan_v3` |
| `cosyvoice-v2` | `longxiaochun_v2` | `longanyang` |

**说明** 同一代际的 flash 与 plus 音色并不通用。声音克隆与声音设计得到的自定义音色 ID 以控制台为准，按原样填入 `Voice`，实际以官方模型与音色列表文档为准。

Sambert 语音合成没有独立的音色表：发音人就是模型名（如 `sambert-zhichu-v1` 知厨、`sambert-beth-v1` 美式英文），报文里没有 voice 参数，换音色即换 `Model`。

实时语音对话与实时翻译使用另一套音色表，且不同代际的服务端默认音色可用性不同：

| 模型 | 音色要求 |
| --- | --- |
| `qwen-audio-3.1-realtime-*` | 建议显式指定，如 `longanfengyue_v3.1`；`Cherry`、`Chelsie` 等不在表内 |
| `qwen-audio-3.0-realtime-*` | 可交由服务端选择默认音色 |
| `qwen3.5-omni-*-realtime` | 可交由服务端选择默认音色；`Cherry` 不可用 |
| `qwen3.8-omni-flash-realtime`、`qwen3.8-livetranslate-flash-realtime` | **必须**显式指定音色，如 `Tina`、`Serena`、`Dylan` |

全双工语音会话（Live）的音色**跟前台模型走**（真机实测跨线报 `invalid_value: Unsupported voice`）：

| 前台模型 | 可用音色 |
| --- | --- |
| `qwen-audio-4.0-realtime-preview` | live 音色：`yunshu`（默认）、`xiaoman`、`wanfeng`、`qingyou`、`poxiao`、`maiya`、`wulong`、`xuesong` |
| `qwen-audio-3.1-realtime-flash` | `_v3.1` 合成音色：服务端默认 `longanqian_v3.1`（列表含 `longanfengyue_v3.1` 等） |

注：`session.created` 快照里固定展示 `voice=yunshu`、`turn_detection={type:duplex}`，这只是快照展示，不代表可跨前台使用。

可通过 `ModelRouting.IsCosyVoiceModel`、`IsQwenAudioTtsModel`、`IsSambertModel`、`IsRealtimeTranscriptionModel`、`IsQwenAudioLiveModel` 等方法自行判断模型归属。`IsQwenAudioRealtimeModel` 与 `IsQwenAudioLiveModel` 两个判定互斥：`qwen-audio-*-live` 名字传给 `QwenRealtimeConversation`（或反过来）会在本地被拦下并指路。

## 错误处理

同步 API 抛出 `DashScopeException`；异步事件通过 `DashScopeErrorEventArgs` 回调。两者都包含 `Code`（SDK 错误码）、`ServerErrorCode` 与 `ServerErrorMessage`（服务端原文）、`TaskId` / `RequestId`（用于向服务端报障）。

| Code | 名称 | 说明 |
| --- | --- | --- |
| 240001 | ConfigInvalid | 配置非法，如访问地址不属于百炼协议 |
| 240002 | IllegalParam | 参数非法，如缺少 API Key、模型名或音频 |
| 240014 | StateInvalid | 当前状态不允许该操作，如连接已关闭后继续发送音频 |
| 240051 | UpdateAudioError | 音频上行失败 |
| 240062 | NetworkError | 网络异常，或对端未按要求关闭连接 |
| 240069 | SocketClosed | 连接被关闭。请结合 `ServerErrorMessage` 判断来源：「任务已取消。」为调用方主动取消；「连接已由本端关闭」为未完成收尾即释放；「连接被服务端关闭」为服务端关闭 |
| 240070 | AuthFailed | 401/403，API Key 无效或未开通模型权限 |
| 240072 / 240073 | HttpSendFailed / HttpReceiveFailed | HTTP 请求发送或接收失败 |
| 240074 / 240075 | HttpResponseInvalid / HttpServerError | 响应内容非法或服务端错误 |
| 240080 | ServerError | 服务端任务失败（`task-failed`） |
| 240091 / 240092 / 240093 | ConnectionTimeout / StartTimeout / StopTimeout | 建连、启动、收尾超时 |

**说明** 业务层面的错误原因以 `ServerErrorCode` 判断，不要仅依据 `Code`。例如模型名已停止服务与配额不足都可能返回 `240080`，但 `ServerErrorCode` 不同。

SDK 不内置自动重试。需要重试时按幂等原则自行控制：

```csharp
for (int attempt = 0; attempt < 3; attempt++)
{
    await using var chat = new QwenRealtimeConversation(options);   // 每轮新建会话
    var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    chat.ResponseCompleted += (_, s) => done.TrySetResult(s.Status == "completed");
    chat.ErrorOccurred     += (_, _) => done.TrySetResult(false);   // 出错也要放行
    await chat.ConnectAsync();
    await chat.AppendAudioAsync(pcm);
    using var grace = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(60));
    bool completed;
    try { completed = await done.Task.WaitAsync(grace.Token); }
    catch (System.OperationCanceledException) { completed = false; }  // 等不到 done：算这轮失败
    await chat.FinishAsync();                     // 等过了再收，收尾只负责断连接
    if (completed) break;
    await Task.Delay(500 * (attempt + 1));   // 退避后重开一轮
}
```

## 在客户端应用中保护 API Key

百炼 API Key 具备账号级调用权限。移动端、桌面端和浏览器应用直接持有 API Key 存在泄露风险，应视为服务端密钥处理。

本 SDK 所访问的接口只接受请求头中的 API Key：实测 `Authorization` 缺失或改用 URL 参数、`x-api-key` 等其他形式携带凭证，握手与调用均返回 `401`。因此**无法通过「把凭证放进 URL」的方式让浏览器或小程序直连**——浏览器的 WebSocket 也不支持自定义请求头。是否存在可替代 API Key 的短期终端凭证，请以百炼控制台的鉴权文档为准。

推荐做法是由应用侧服务完成鉴权与转发：

1. 客户端使用业务账号登录自建服务，建立会话。
2. 客户端与自建服务之间建立 WebSocket 连接，由服务校验会话后再转发音频。
3. 服务端持有 API Key，与百炼建立上游连接并双向转发数据帧。
4. 使用本 SDK 时，将 `Options.Url` 指向自建服务的中继地址。中继的握手请求需透传或改写 `Authorization`、`X-DashScope-WorkSpace`，并保持 `/api-ws/v1/inference`、`/api-ws/v1/realtime` 路径。

**注意** SDK 校验访问地址需包含 `dashscope` 或 `maas` 标识，用于拒绝非百炼协议地址。自建中继的域名或路径中需保留 `dashscope` 字样，或改用不受该校验限制的通用客户端。

## 运行示例工程

仓库自带示例工程 `samples/DashScope.Cli`，8 项能力全覆盖，同时作为调试工具。工程为 `net8.0;net10.0` 多目标，`dotnet run` 必须带 `-f`。

```bash
export DASHSCOPE_API_KEY=sk-xxxxxxxx
dotnet run --project samples/DashScope.Cli -f net8.0 -- tts --text "今天天气不错。" \
  --model qwen-audio-3.1-tts-flash --voice longanfengyue_v3.1 \
  --sample-rate 16000 --format pcm --output t.pcm
dotnet run --project samples/DashScope.Cli -f net8.0 -- asr   --audio t.pcm
dotnet run --project samples/DashScope.Cli -f net8.0 -- flash --audio t.pcm --format pcm --sample-rate 16000
dotnet run --project samples/DashScope.Cli -f net8.0 -- chat  --audio t.pcm --output down.pcm
dotnet run --project samples/DashScope.Cli -f net8.0 -- live  --audio t.pcm --output live.pcm   # 全双工会话（Live 方言）
dotnet run --project samples/DashScope.Cli -f net8.0 -- sambert --text "白日依山尽，黄河入海流。" \
  --model sambert-zhichu-v1 --sample-rate 48000 --format wav --output s.wav
dotnet run --project samples/DashScope.Cli -f net8.0 -- filetrans \
  --file-url https://dashscope.oss-cn-beijing.aliyuncs.com/samples/audio/paraformer/hello_world_female2.wav
dotnet run --project samples/DashScope.Cli -f net8.0 -- translate --audio t.pcm --source zh --target en
dotnet run --project samples/DashScope.Cli -f net8.0 -- tts --model qwen-audio-3.1-tts-next \
  --text-prompt "雨夜，窗外细雨声，一段缓慢的钢琴独奏进入。" --text "场景音。" \
  --sample-rate 48000 --format pcm --output scene.pcm
dotnet run --project samples/DashScope.Cli -f net8.0 -- models   # 已验证可用的模型清单（★=默认）
dotnet run --project samples/DashScope.Cli -f net8.0 -- --help      # 全部命令与选项
dotnet run --project samples/DashScope.Cli -f net8.0 -- tts --help  # 单个命令的选项
```

缺少必填参数、参数取值非法或指定的音频文件不存在时，示例仅输出一行用法提示并以退出码 1 结束。

## 版本与兼容性

- NuGet 依据目标框架从 `lib/net8.0` 或 `lib/net10.0` 自动选择程序集。
- 依赖组为空，升级 SDK 不会引入传递依赖。
- 每个版本的源码 tag 与发布包一一对应，报障时请提供下方「构建标识」。
- 报障时请提供构建标识，服务端可据此定位到具体构建版本。

```csharp
using System.Reflection;

var asm = typeof(DashScope.ModelRouting).Assembly;
Console.WriteLine(asm.GetName().Version);                    // 程序集版本
Console.WriteLine(asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!
    .InformationalVersion);                                  // 报障时提供这个
```

## 版本历史

- 1.2.0（2026-11-24）：新增 **Qwen-Audio-Live 全双工语音会话**（`DashScope.Qwen.QwenLiveConversation`，
  `qwen-audio-3.1-live`）：第三套事件方言（`session.input_audio.append` 上行、`session.close` →
  `session.closed` 收尾），`session.update` 必带前台模型与任务委派（client/responses），音色跟前台模型走，
  按会话秒计费（最少 3 秒）。通道把 `session.closed` 视为终态回执并在收到后主动断连（实测服务端发完
  该帧不关 TCP）。真机闭环：TTS 问句 → Live 语音回答 → 24k 回转写与字幕一致。示例 CLI 增 `live` 命令。
- 1.1.1（2026-11-18）：合成计费口径修正——`qwen-audio-*-tts-*` 按 token 计费，SDK 透出 task-finished 的
  usage（`Usage` / `SynthesisUsage`）。
- 1.1.0：新增 Sambert 语音合成（`streaming=out` 单发方言）。
- 1.0.0：首个版本，能力面对齐 C++ 端侧 SDK 的 6 个 DashScope 示例。
