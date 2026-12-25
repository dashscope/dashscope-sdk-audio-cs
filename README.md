# DashScope Speech SDK for C#

[![License](https://img.shields.io/badge/license-Apache%202.0-blue.svg)](LICENSE)

English | [中文](README_zh.md)

A pure managed C# (.NET) implementation of the speech capabilities of Alibaba
Cloud Model Studio (DashScope). It speaks the raw WebSocket / HTTPS protocols
using only `ClientWebSocket`, `HttpClient` and `System.Text.Json`: **zero
third-party dependencies, zero native libraries, zero local algorithms** (no
wake word, local VAD / AEC / recording / audio decoding — everything is
cloud-side). Only the Model Studio (DashScope) protocol is implemented; the
legacy NLS gateway protocol is not.

The C# SDK is the reference implementation of the DashScope speech SDK family:
the official [dashscope-sdk-audio-go](https://github.com/dashscope/dashscope-sdk-audio-go),
[dashscope-sdk-audio-php](https://github.com/dashscope/dashscope-sdk-audio-php)
and [dashscope-sdk-audio-ruby](https://github.com/dashscope/dashscope-sdk-audio-ruby)
share its 240xxx error-code contract, model-family routing rules and the same
set of on-device verified facts.

## Capabilities

| Capability | Class | Transport | Notes |
| --- | --- | --- | --- |
| Real-time speech recognition | `DashScope.Speech.FunAsrSpeechTranscriber` | WebSocket full-duplex, task protocol | run-task / continue-task / finish-task |
| Streaming text-to-speech | `DashScope.Speech.CosyVoiceSpeechSynthesizer` | WebSocket full-duplex, task protocol | chunked text upstream, binary audio downstream |
| Sambert TTS | `DashScope.Speech.SambertSpeechSynthesizer` | WebSocket, task protocol (one-shot dialect) | `streaming=out`, full text in run-task; voice = model name; Beijing region only |
| File transcription (async) | `DashScope.Transcription.FunAsrFileTranscriber` | HTTPS submit + polling | long audio, speaker diarization |
| File transcription (flash) | `DashScope.Transcription.FunAsrFlashFileTranscriber` | HTTPS single call (optional SSE) | local files auto-converted to data URIs |
| Real-time voice conversation | `DashScope.Qwen.QwenRealtimeConversation` | WebSocket, session events | OpenAI Realtime style; function calling |
| Full-duplex voice session (Live) | `DashScope.Qwen.QwenLiveConversation` | WebSocket, Live event dialect | front-model Q&A + task delegation; billed per session second |
| Real-time translation | `DashScope.Qwen.QwenLiveTranslator` | WebSocket, session events | translated speech and captions |

The authoritative model availability list and defaults come straight from the
CLI: `dashscope models` (★ = default, ✗ = known unavailable — don't try).
Per-model and per-voice on-device tables and protocol details live in
[usage.md](usage.md) (Chinese).

## Requirements & installation

- **Target frameworks `net8.0;net10.0`** from a single source tree — no `#if`
  branches, no polyfill packages. net8.0 (LTS) is the compatibility floor; the
  package ships `lib/net8.0` + `lib/net10.0` and NuGet picks by consumer TFM.
  Binaries also run on a newer runtime alone (`RollForward=Major`).
- Building requires the .NET 10 SDK; running only needs a .NET 8 or .NET 10 runtime.
- No third-party NuGet dependencies — BCL only.

```bash
dotnet add package DashScope.Audio
```

For air-gapped environments, download `DashScope.Audio.<ver>.nupkg` from
nuget.org on a connected machine and add the containing folder as a local feed
(`dotnet nuget add source /path/to/pkgdir`); or vendor the source — the SDK is
a single BCL-only project, reference `src/DashScope/DashScope.csproj` directly
or add the repo as a git submodule.

API key: `export DASHSCOPE_API_KEY=sk-...` (create one in the
[Model Studio console](https://bailian.console.aliyun.com/)), or set
`ApiKey` on any Options object.

## Quick start

### Real-time speech recognition

```csharp
using DashScope.Speech;

await using var asr = new FunAsrSpeechTranscriber(new FunAsrTranscriberOptions
{
    ApiKey = "sk-...",
    Model = "qwen-audio-3.1-asr-flash-streaming",   // or fun-asr-realtime; -message hides partials by default
    SampleRate = 16000,
});
asr.PartialResult += (_, e) => Console.WriteLine($"[partial] {e.Sentence.Text}");
asr.SentenceEnd   += (_, e) => Console.WriteLine($"[final] {e.Sentence.Text}");
asr.Failed        += (_, e) => Console.Error.WriteLine(e);

await asr.StartAsync();                       // connect + run-task, wait for task-started
await asr.SendAudioAsync(pcmFrame);           // 16 kHz mono 16-bit PCM, ~20 ms / 640 B realtime pacing
await asr.StopAsync();                        // finish-task, returns after the last sentence
```

### Streaming text-to-speech

```csharp
await using var tts = new CosyVoiceSpeechSynthesizer(new CosyVoiceSynthesizerOptions
{
    ApiKey = "sk-...", Model = "qwen-audio-3.1-tts-flash", Voice = "longanfengyue_v3.1",
    Format = "pcm", SampleRate = 22050,
});
tts.AudioReceived += (_, chunk) => fileStream.Write(chunk.Span);
await tts.StartAsync();
await tts.SendTextAsync("今天天气不错");       // send repeatedly to mimic streaming input
await tts.SendTextAsync("适合出门走走");
await tts.StopAsync();                        // finish-task, waits for all audio

// or one-shot:
byte[] pcm = await tts.SynthesizeAsync(["今天天气不错", "适合出门走走"]);
```

With `Format=mp3/opus` the SDK passes encoded chunks through untouched (no
local decoding) — stream them to a player or decode yourself.

### Sambert TTS

```csharp
await using var tts = new SambertSpeechSynthesizer(new SambertSynthesizerOptions
{
    ApiKey = "sk-...", Model = "sambert-zhichu-v1",   // voice = model name, no Voice param
    Format = "wav", SampleRate = 48000,
});
byte[] wav = await tts.SynthesizeAsync("白日依山尽，黄河入海流。");
```

Unlike `CosyVoiceSpeechSynthesizer`, Sambert uses the `streaming=out` one-shot
dialect — the full text rides in the run-task frame (no continue/finish), the
server drives the close, one instance per task. Beijing region only.

### File transcription (async, two-phase)

```csharp
using DashScope.Transcription;

using var client = new FunAsrFileTranscriber(new FileTranscriberOptions { ApiKey = "sk-..." });
var outputs = await client.TranscribeAsync(new FileTranscriptionRequest
{
    Model = "qwen-audio-3.1-asr-flash-filetrans",   // or fun-asr, paraformer-v2
    FileUrls = ["https://example.com/a.wav"],
    DiarizationEnabled = true,
});
foreach (var (subtask, transcription) in outputs)
    Console.WriteLine(transcription.Transcripts[0].Text);   // transcription_url fetched & parsed for you
```

Step-by-step is available too: `SubmitAsync` → `WaitForCompletionAsync` →
`DownloadTranscriptionAsync`; `CancelTaskAsync` maps to
`POST /api/v1/tasks/{id}/cancel` (PENDING only). Result files are presigned
URLs downloaded without `Authorization` (see Behavior notes).

### File transcription (flash, single call / SSE)

```csharp
using var flash = new FunAsrFlashFileTranscriber(new FlashFileTranscriberOptions { ApiKey = "sk-..." });
var result = await flash.TranscribeAsync(new FlashTranscriptionRequest
{
    Model = "qwen-audio-3.1-asr-flash",
    Audio = "/path/to/a.wav",      // public URL / data: URI / local path (auto Base64)
    Format = "wav",
});
Console.WriteLine(result.Sentence.Text);
// streaming: await foreach (var r in flash.TranscribeStreamingAsync(request)) ...
```

### Real-time conversation / translation / full-duplex Live sessions

```csharp
using DashScope.Qwen;

await using var chat = new QwenRealtimeConversation(new QwenRealtimeConversationOptions
{
    ApiKey = "sk-...", Model = "qwen-audio-3.1-realtime-plus", Voice = "longanfengyue_v3.1",
    TurnDetectionMode = QwenTurnDetectionMode.ServerVad,   // or PushToTalk
});
chat.UserTranscriptCompleted += (_, e) => Console.WriteLine($"[me] {e.Text}");
chat.AssistantTextDelta      += (_, e) => Console.Write(e.Delta);
chat.AssistantAudioChunk     += (_, e) => play24k(e.Pcm);   // 24 kHz mono 16-bit PCM
chat.FunctionCallReceived    += async (_, e) =>
    await chat.SendFunctionCallOutputAsync(e.CallId, "{\"city\":\"Hangzhou\"}");

await chat.ConnectAsync();                                  // session.created + session.update
await chat.AppendAudioAsync(pcmFrame);                      // 16k PCM, base64-embedded upstream
await chat.FinishAsync();   // finish mode auto-selected per model family (see Behavior notes)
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
// Qwen-Audio-Live: same endpoint, third event dialect (qwen-audio-*-live)
await using var live = new QwenLiveConversation(new QwenLiveConversationOptions
{
    ApiKey = "sk-...",
    FrontModel = "qwen-audio-4.0-realtime-preview",   // required in session.update; 3.1-flash needs ServerVad
    Voice = "yunshu",                                  // must match the front model's line
    Delegation = QwenLiveDelegationMode.Client,        // Responses needs ResponsesModel; None stays silent
});
live.AssistantTextDelta  += (_, e) => Console.Write(e.Text);   // front captions (deltas)
live.AssistantAudioChunk += (_, e) => play24k(e.Pcm);          // front speech (24 kHz)
await live.ConnectAsync();
await live.AppendAudioAsync(pcmFrame);   // session.input_audio.append: 16k, 40 ms / 1280 B continuously
await live.FinishAsync();                // session.close → session.closed: final billed seconds land here
Console.WriteLine($"billed {live.Usage?.Seconds}s (per session second, min 3s)");
```

After the last audio frame of a file, append ~1 s of silence or the server VAD
never closes the turn (same for Live; duplex sessions must keep feeding frames
to hold the timeline).

## Sample CLI

```bash
# multi-target project: pass -f (use -f net8.0 to verify the same source on the LTS runtime)
dotnet run --project samples/DashScope.Cli -f net10.0 -- <command> [options]

dashscope asr        --audio speech_16k.pcm
dashscope tts        --text "hello|world" --output out.pcm
dashscope sambert    --text "白日依山尽。" --output out.wav --sample-rate 48000
dashscope filetrans  --file-url https://example.com/a.wav [--diarization]
dashscope flash      --audio a.wav [--stream]     # bare local pcm/wav needs --sample-rate
dashscope chat       --audio speech_16k.pcm --output response.pcm [--push-to-talk] [--tools tools.json]
dashscope live       --audio speech_16k.pcm --output response_24k.pcm [--front ...] [--delegation client|responses]
dashscope translate  --audio speech_16k.pcm --source zh --target en
dashscope models     [--face asr|tts|sambert|filetrans|flash|chat|live|translate] [--names-only]
```

End-to-end self-loop without external material: `tts` → `asr` / `flash` /
`chat` / `live` all consume the same synthesized file (see README_zh).

## Behavior notes (on-device verified)

- **Auth headers are case-semantic**: the WSS handshake sends
  `Authorization: bearer <sk>` (lowercase), HTTP sends `Authorization: Bearer
  <sk>`. The gateway treats the two differently; both are sent verbatim.
  Optional `X-DashScope-WorkSpace` header.
- **SDK identity header**: both transports carry
  `x-dashscope-sdk-client: csharp-sdk/<version>/audio`, same shape as
  `java-sdk/*` and `python-sdk/*`. The version comes from the single
  `<Version>` in the csproj and follows every release automatically.
- **Three Realtime finish modes**, chosen automatically by model family,
  overridable via `Options.FinishMode` (CLI `--finish-mode`):
  `qwen-audio-*-realtime` → `FinishWithoutWait` (accepts `session.finish` but
  never answers with `session.finished`); omni models → `CloseOnly` (sending
  finish is rejected: `Invalid value: 'session.finish'`); others →
  `FinishAndWait`. A server-side disconnect replacing `session.finished` still
  converges as a normal end, never `240093`.
- **Live dialect** (`QwenLiveConversation`): conversation-surface events like
  `input_audio_buffer.append` / `session.finish` are all rejected on this
  surface (`unsupported_event`), binary frames too; `session.close` →
  `session.closed` carries the final billed seconds, and `session.usage.updated`
  reports cumulatively about every 5 s. The two surfaces' model names are
  mutually exclusive, intercepted locally with error 240002. The server does not
  close the TCP after `session.closed`, so the channel disconnects on receipt.
- **Split billing for synthesis**: `qwen-audio-*-tts-*` bills by tokens;
  `cosyvoice-*` and Sambert bill by characters. Exposed via `Usage` /
  `SynthesisUsage` after the task finishes.
- **Voice tables are per model line**: the 3.1 synthesis line only accepts
  `_v3.1` voices (cross-line gives `Engine error [411]` / `418`), the 3.0 line
  rejects `_v3.1`, Realtime conversation has its own table. All three are
  documented in usage.md.
- **Downloading transcription results sends no Authorization and no
  Content-Type on GET**: results are presigned URLs (usually on OSS) — the
  signature already covers Content-Type, so the extra header yields
  `SignatureDoesNotMatch`. Locked by tests.
- **Model-name routing lives in `ModelRouting`** (a faithful port of the C++
  SDK's `IsModelMatchWithDate` / `IsQwenAudioModelMatch`). Unknown model names
  are always passed through unchanged — new models work without an SDK update,
  they just fall back to the conservative `FinishAndWait`.
- Occasional **server-side truncation** on the Realtime path
  (`response.status=failed` or a missing `response.done`) is surfaced via
  `QwenResponseSummary.Status` / `FailureReason`; retry at the call site.

## Build & test

```bash
dotnet build          # produces net8.0 + net10.0 (zero warnings under -warnaserror)
dotnet test           # both TFMs, fully offline
```

All tests run **offline** — no API key, no network. The protocol layer uses
self-written loopback WebSocket / HTTP mini servers (`MiniWebSocketServer.cs`,
`MiniHttpServer.cs`) that perform a real handshake and exchange frames in the
official sequence; payload building and parsing are checked field by field
against `InternalsVisibleTo` internals. GitHub Actions runs the same gate on
every push, plus a compile of every `usage.md` sample against the built dll.

## Release & delivery

Releases are tagged (`vX.Y.Z`) in this repository and published to nuget.org;
normal integration is just `dotnet add package DashScope.Audio`. The
`scripts/release.sh` tool remains for fully air-gapped customers: it builds the
offline delivery bundle (nupkg + sample project + usage.md + SHA256SUMS) behind
13 hard gates (clean dual-TFM build with warnings as errors, offline tests,
package-content audit, every usage.md sample compiled, isolated-cache offline
restore rehearsal, zip re-verification). See `./scripts/release.sh --help`.

The single source of the package id is `<PackageId>` in the csproj (currently
`DashScope.Audio`, aligned with the `dashscope` GitHub organization just like
the PHP/Ruby SDKs); `<AssemblyName>` stays `DashScope`, so `using DashScope;`
never changes — migrating from an older offline `Bailian.DashScope` package is
a one-line `PackageReference` rename.

## Repository layout

```
src/DashScope/            SDK library (net8.0 + net10.0, zero dependencies)
  ModelRouting.cs         model-family routing + Realtime finish-mode choice
  Internal/               WebSocket transport, run-task protocol, Realtime channel, JSON utils
  Speech/                 recognition / streaming TTS / Sambert
  Qwen/                   conversation / translation / full-duplex Live sessions
  Transcription/          file transcription (async + flash)
samples/DashScope.Cli/    sample CLI (8 capabilities + on-device verified model list)
tests/DashScope.Tests/    offline unit tests + loopback protocol flows
usage.md                  customer-facing integration guide (Chinese, deep tables)
scripts/release.sh        air-gapped delivery bundle tool (optional)
scripts/usage_samples.py  compiles every usage.md code sample
```

## License

Apache License 2.0 — see [LICENSE](LICENSE) and [NOTICE](NOTICE).
