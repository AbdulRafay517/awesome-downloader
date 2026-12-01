# Backend Port: Node Sidecar → C# In-Process Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Remove Node.js from the shipped product. The download backend (`core/`, `sidecar/`, `desktop/*.cjs`) becomes C# inside `AwesomeDownloader.Core` and runs in the WinUI process. The browser native host (`integration/native-host.cjs` + the runtime-compiled `NativeHostLauncher.cs`) becomes one prebuilt NativeAOT exe.

**Architecture:** A `Backend` class in `AwesomeDownloader.Core` replaces `SidecarClient`. It keeps the same public surface: `CallAsync(method, params)`, `CallAsync<T>`, `UpdateSettingsAsync`, `ShutdownAsync`, and the events `Changed`, `Completed`, `OpenProgressRequested` and `ErrorReported`. As a result the ~15 UI call sites only rename `Sidecar` to `Backend`. Handlers receive `JsonElement` params, exactly as the JS handlers received untyped objects, so every validation rule and error message ports 1:1. The JS sources are the **behavioral reference** until Task 11 deletes them. "Port X" means "same inputs, same outputs, same error messages as X".

**Tech Stack:** .NET 10, `System.Net.Http` (`SocketsHttpHandler`), `System.Text.Json`, `TcpListener` (bridge), xUnit v3, NativeAOT (native host). External tools: `ffmpeg.exe` (same build ffmpeg-static ships), `yt-dlp.exe` (vendor, optional), `deno.exe` (yt-dlp's JS runtime).

**Spec:** There is no separate spec. This plan implements the user's request ("refactor the backend from node to rust"), narrowed by four decisions made in this session:
1. **C# in-process, not Rust.** The user chose this after a comparison: one toolchain, and the protocol and process lifecycle are deleted.
2. **SABR is deferred to a later plan.** The `googlevideo` library is dropped. SABR payloads from the extension are mapped to yt-dlp by itag (Task 6).
3. **Deno is bundled** as yt-dlp's JS runtime, replacing `--js-runtimes node:…`.
4. **Both the sidecar and the native host are ported.** Node stays only as a dev/CI tool for the extension tests and `scripts/release-metadata.mjs`.

## Global Constraints

- Code is edited in WSL. Every `dotnet`, `makensis` and PowerShell command runs through `scripts/win.sh "<command>"` (it mirrors the repo to `%USERPROFILE%\dev\awesome-downloader`).
- `app/Directory.Build.props` applies to all projects: `net10.0-windows10.0.19041.0`, x64, `Nullable` enabled, `TreatWarningsAsErrors=true`. New code must build warning-free.
- JSON uses `JsonSerializerDefaults.Web` (camelCase, case-insensitive) everywhere. `downloads.json` written by the Node build **must load unchanged**: same top-level shape `{version:1, settings, downloads}` and the same field names.
- Persisted history never contains `headers` (credentials). Snapshots never contain `segments`, `headers` or `validator` (see `snapshot()` in `core/engine.mjs:75`).
- User-visible error strings are copied verbatim from the JS. Existing tests and UI text depend on them.
- The bridge listens on `127.0.0.1` only, default port `17843`. `bridge.json` is `{port, token}` in the data dir, and the token is 32 random bytes as lowercase hex.
- Native messaging host name stays `com.awesome.downloader`. Extension IDs and `EXTENSION_ID = dnolinbkicmedadaigcedkmndcpahmml` are unchanged. `extension/` is not modified.
- No new NuGet packages in `AwesomeDownloader.Core` (the BCL covers HTTP, JSON, processes, crypto and the registry via `Microsoft.Win32.Registry`, which is in the Windows TFM).
- Tool binaries are pinned by exact version and SHA-256 in `scripts/fetch-tools.ps1`, the same pattern as today's `scripts/fetch-node.ps1`.
- No SonarQube project exists for this repo (see `docs/superpowers/followups/2026-12-01-winui3-shell.md`). Quality gate = `dotnet build` warning-free + `dotnet test` green + `npm test` (extension tests) green.

## Review Focus

1. **Old history files.** A user upgrades with `downloads.json` from the Node build, with paused segmented downloads, an HLS download mid-way, and a stale `status: "downloading"`. Expected: everything loads, transient statuses become `paused`, and resume continues from the bytes on disk. The test goes in Task 2 (`LoadsNodeWrittenHistory`), using a fixture captured from the JS engine.
2. **Shutdown with in-flight work.** The user quits during a 45 s `/formats` call and two active transfers. Expected: the app exits within 5 s, transfers stop as `paused`, history is saved, and `bridge.json` is removed. The test goes in Task 8 (`ShutdownDoesNotWaitForSlowBridgeRequest`).
3. **Event storms on the UI thread.** `Changed` fires every 500 ms per active download from thread-pool threads. Expected: no UI freeze and no handler exceptions escaping. `App.Post` already marshals events. The test goes in Task 8 (`ChangedSubscriberExceptionDoesNotStopOthers`).
4. **Port already in use.** A second instance, or an old Node sidecar still alive during an upgrade, holds 17843. Expected: the backend starts without a bridge, `ErrorReported("Browser connection unavailable", …)` fires once, and downloads still work. The test goes in Task 7 (`PortInUseReportsErrorAndContinues`).
5. **SABR clicks from an old extension.** The extension still sends `sabr` payloads. Expected: the download proceeds through yt-dlp at the picked itags, with no "unknown field" or crash. The test goes in Task 6 (`SabrPayloadMapsToYtDlpItags`).

---

## File Structure

```
app/AwesomeDownloader.Core/Backend/
  Http.cs                 ValidUrl, CleanHeaders, SendAsync (manual redirects), ProbeAsync, TransientStatus, RetryAfter   ← core/http.mjs
  Names.cs                SafeFilename, SuggestedName, CategoryFor, Categories                                          ← engine.mjs:12-41
  DownloadState.cs        mutable persisted model (DownloadState, SegmentState, EngineSettings) + HistoryStore          ← engine.mjs persist/init
  DownloadEngine.cs       queue, tick, add/review/action, settings, throttle, direct+segmented transfer, assemble        ← engine.mjs
  Hls.cs                  ParseHls, ResolveHlsAsync, ScopedHeaders + engine HLS runner (partial class)                   ← core/hls.mjs + runHls
  Media.cs                MuxTracksAsync, ConvertMediaAsync (ffmpeg) + paired-tracks runner (partial class)               ← core/mux.mjs + runPairedTracks
  YouTube.cs              YoutubeUrl, ChoicesFromInfo, YoutubeError, FormatsAsync (cache), DownloadAsync, MapSabr         ← core/youtube.mjs
  ToolPaths.cs            record ToolPaths(string Ffmpeg, string? YtDlp, string? Deno)
  Bridge.cs               loopback HTTP on TcpListener; /health /downloads /formats                                    ← core/bridge.mjs
  BrowserIntegration.cs   Definitions, FindBrowserExecutable, Open*, RegisterBrowser, ConnectInstalledBrowsers, ReadProfile ← desktop/*.cjs
  Backend.cs              facade: StartAsync, CallAsync dispatch, events, uiReady gate, shutdown                       ← sidecar/host.mjs
app/AwesomeDownloader.Core/SidecarClient.cs          DELETE (Task 8)
app/AwesomeDownloader.Core.Tests/Backend/*.cs        ported tests + TestServer.cs (loopback HTTP fixture)
app/AwesomeDownloader.NativeHost/                    NativeAOT console exe → native-host.exe                       ← integration/native-host.cjs
app/AwesomeDownloader.NativeHost.Tests/              (or tests inside Core.Tests referencing the exe project)
scripts/fetch-tools.ps1                              replaces fetch-node.ps1: ffmpeg.exe + deno.exe → build/runtime/
```

`Backend/` is a folder, not a project. Files that share the engine's private state are `partial class DownloadEngine` (Hls.cs, Media.cs). Free functions are `static class`es.

---

### Task 1: HTTP primitives

**Files:**
- Create: `app/AwesomeDownloader.Core/Backend/Http.cs`
- Create: `app/AwesomeDownloader.Core.Tests/Backend/TestServer.cs`, `app/AwesomeDownloader.Core.Tests/Backend/HttpTests.cs`
- Reference: `core/http.mjs`, `tests/http-security.test.mjs`, `tests/http-redirect.test.mjs`, the probe tests in `tests/engine.test.mjs:242-404`

**Interfaces:**
- Produces:
  - `static string Http.ValidUrl(string? value)`: throws `InvalidOperationException` with the JS messages.
  - `static Dictionary<string,string> Http.CleanHeaders(IReadOnlyDictionary<string,string>? input)`: lowercase keys. Always includes `user-agent: AwesomeDownloader/0.1` and `accept-encoding: identity`. Allowed keys: `referer, cookie, authorization, origin, user-agent, accept`. Rejects values that are longer than 32768 or contain CR or LF.
  - `static Task<HttpResponse> Http.SendAsync(string url, HttpMethod method, IReadOnlyDictionary<string,string> headers, CancellationToken ct)`. `HttpResponse` is an `IDisposable` record `(int Status, IReadOnlyDictionary<string,string> Headers /*lowercase names, response + content headers*/, string FinalUrl, HttpResponseMessage Message)`. The body is read via `Message.Content.ReadAsStreamAsync`.
  - `static Task<ProbeInfo> Http.ProbeAsync(string url, IReadOnlyDictionary<string,string> headers, CancellationToken ct)`, where `record ProbeInfo(int Status, IReadOnlyDictionary<string,string> Headers, string Url, long? Total, bool Ranges, string? Validator)`.
  - `static bool Http.TransientStatus(int status)`, `static TimeSpan? Http.RetryAfter(string? value, DateTimeOffset now)`.
  - `static readonly HttpClient Http.Client`: one `SocketsHttpHandler { AllowAutoRedirect=false, AutomaticDecompression=None, UseCookies=false, ConnectTimeout=30s }`.
  - `static Stream Http.IdleTimeout(Stream body, TimeSpan idle, CancellationToken ct)`: wraps a body so that 30 s without bytes throws `IOException("Connection timed out.")` (port of `req.setTimeout(30000)`).
  - `TestServer` (tests only): `TestServer.Start(Func<TestRequest, TestResponse, Task> handler)` on `127.0.0.1:0`, exposing `string Url` and `IAsyncDisposable`. `TestRequest(string Method, string Path, IReadOnlyDictionary<string,string> Headers)`. `TestResponse` has `WriteHeadAsync(int status, IDictionary<string,string> headers)`, `WriteAsync(ReadOnlyMemory<byte>)` and `Abort()`. Build it on `TcpListener` with a tiny HTTP/1.1 writer so tests control status codes, headers and truncation exactly, like the JS fixtures.

- [ ] **Step 1: Write the failing tests** in `HttpTests.cs` (each mirrors a JS test, same messages):
  - `ValidUrlRejectsFileJavascriptAndCredentials`: `file:///c:/x`, `javascript:alert(1)` → "Only HTTP and HTTPS downloads are supported."; `http://u:p@h/` → "Use request headers for authentication, not credentials in URLs."; a 16385-char URL → "Invalid download URL."
  - `CleanHeadersDropsInjectionAndTransportHeaders`: `{"Cookie":"a","x-evil":"1","referer":"a\r\nb","accept-encoding":"gzip"}` → exactly `{cookie:"a", user-agent:"AwesomeDownloader/0.1", accept-encoding:"identity"}`.
  - `CrossOriginRedirectStripsRefererAndCredentials`: server A 302 → server B. B sees no `cookie`, `authorization`, `origin` or `referer`. A same-origin redirect keeps all four.
  - `RedirectLoopStopsAfterTenHops`: throws "Too many redirects."
  - `ProbeRetriesTransientHeadAndHonoursRetryAfter`: two HEAD 503s (`retry-after: 0`), then 200. Three HEADs are seen.
  - `ProbeStopsAfterFourAttempts`: always 503 → "Server returned HTTP 503 after 4 probe attempts."
  - `ProbeRefusesLongCooldown`: `retry-after: 120` → message starting "The server requested a longer cooldown. Retry after 120 seconds."
  - `ZeroLengthHeadFallsBackToRangedGet`: HEAD says `content-length: 0`. GET `Range: bytes=0-0` returns 206 `content-range: bytes 0-0/5000` → `Total == 5000`, `Ranges == true`.
  - `ZeroLengthHeadConfirmedBy416IsEmptyFile`: → `Total == 0`, `Ranges == false`.
  - `RetryAfterParsesSecondsAndDates`: `"5"` → 5 s; an HTTP date 10 s ahead → ~10 s; `"soon"` → null. `TransientStatus`: 408, 429, 500 and 503 are true; 501, 505 and 404 are false.
- [ ] **Step 2: Run and verify they fail.** `scripts/win.sh "dotnet test app/AwesomeDownloader.slnx -c Release --filter FullyQualifiedName~HttpTests"`. Expected: build errors, because `Http` doesn't exist yet.
- [ ] **Step 3: Implement `Http.cs`** as a port of `core/http.mjs`. Validator rule: a strong `etag`, otherwise `last-modified`, otherwise null. Retry backoff when no `Retry-After` is given: `250ms * 2^attempt`.
- [ ] **Step 4: Run the tests and verify they pass.** Same command. Expected: all `HttpTests` pass.
- [ ] **Step 5: Commit.** `git add app/AwesomeDownloader.Core/Backend/Http.cs app/AwesomeDownloader.Core.Tests/Backend && git commit -m "feat(core): port HTTP primitives to C#"`

---

### Task 2: Names, persisted model, history store, settings validation

**Files:**
- Create: `app/AwesomeDownloader.Core/Backend/Names.cs`, `app/AwesomeDownloader.Core/Backend/DownloadState.cs`
- Create: `app/AwesomeDownloader.Core.Tests/Backend/NamesTests.cs`, `app/AwesomeDownloader.Core.Tests/Backend/HistoryTests.cs`, `app/AwesomeDownloader.Core.Tests/Backend/Fixtures/node-history.json`

**Interfaces:**
- Produces:
  - `static string Names.SafeFilename(string? value)`, `static string Names.SuggestedName(string url, string? contentDisposition)`, `static string Names.CategoryFor(string filename)`, `static readonly string[] Names.Categories = ["Video","Audio","Archives","Documents","Programs","Other"]`.
  - `sealed class DownloadState`: mutable, with every field the JS writes: `id, url, audioUrl, outputFormat, youtubeFormat, filename, explicitFilename, category, explicitCategory, description, status, needsReview, scheduledAt, downloaded, total, speed, connections, error, notice, path, directory, createdAt, completedAt, segments, validator, resumable, kind, duration, estimated, playlistIdentity, hlsFilenameResolved, cleanupError`. It also has `[JsonIgnore] Dictionary<string,string>? Headers`. Add `[JsonExtensionData] Dictionary<string, JsonElement>? Extra` so unknown Node fields round-trip.
  - `sealed class SegmentState { long Start; long? End; long Downloaded; bool Done; string? Url; }`.
  - `sealed class EngineSettings`: the fields from `engine.mjs:53` plus `HideCompletionDialog`. `static EngineSettings Validate(EngineSettings current, JsonElement patch)` returns the new settings or throws with the JS messages ("Invalid maxConcurrent.", "Choose an absolute download folder.", "Invalid category folder.", …).
  - `static class HistoryStore { Task<(JsonElement? Settings, List<DownloadState> Downloads)> LoadAsync(string path); Task SaveAsync(string path, EngineSettings s, IReadOnlyList<DownloadState> d); }` (raw settings; the engine applies `EngineSettings.Validate(EngineSettings.Defaults(downloadDir), loaded)` like JS `init`): atomic write via `.tmp`, then `File.Move(overwrite:true)`. Saves are serialized through one `SemaphoreSlim`.

- [ ] **Step 1: Write the failing tests.**
  - `ReservedWindowsNamesAreSanitized`: `SafeFilename("con.txt") == "download_con.txt"`, `SafeFilename("a:b?.txt") == "b_.txt"` (win32 basename strips the `a:` drive prefix, as in JS), `SafeFilename("x. . ") == "x"`.
  - `LongFilenamesKeepExtension`: 300×"a" + ".mp4" → length 180, ending in ".mp4".
  - `MalformedExtendedFilenameFallsBackToPlain`: `SuggestedName("http://h/p/x.bin", "attachment; filename*=UTF-8''%E0%A4%A; filename=\"plain.zip\"") == "plain.zip"`; no disposition → `"x.bin"`.
  - `CategoryForMapsExtensions`: `.mkv` → Video, `.flac` → Audio, `.iso` → Archives, `.epub` → Documents, `.msix` → Programs, `.xyz` → Other.
  - `LoadsNodeWrittenHistory`: load `Fixtures/node-history.json`, a file **generated by the current JS engine**. Before Task 11 deletes the JS, run a short Node script that adds one queued, one paused segmented, one HLS and one completed download and copy the output. Assert that a `downloading` status loads as `paused`, segments and `playlistIdentity` survive, and a save→load round-trip keeps `Extra` fields.
  - `HistoryNeverContainsHeaders`: a state with `Headers={cookie:"secret"}` saves a file that does not contain `"secret"`.
  - `SettingsRejectInvalidChanges`: `{maxConcurrent:0}` → "Invalid maxConcurrent."; `{connections:33}` → "Invalid connections."; `{defaultDirectory:"rel"}` → "Choose an absolute download folder."; `{startWithWindows:"yes"}` → "Invalid startWithWindows."; `{speedLimitKbps:1.5}` → "Invalid speedLimitKbps.".
- [ ] **Step 2: Run and verify they fail.** `scripts/win.sh "dotnet test app/AwesomeDownloader.slnx -c Release --filter FullyQualifiedName~NamesTests|FullyQualifiedName~HistoryTests"`. Expected: build errors.
- [ ] **Step 3: Implement** `Names.cs` and `DownloadState.cs`. `SafeFilename` uses `Path.GetFileName` with **Windows** semantics, the equivalent of `path.win32.basename`: split on both `\` and `/`.
- [ ] **Step 4: Run the tests and verify they pass.** Same command → PASS.
- [ ] **Step 5: Commit.** `git commit -m "feat(core): port filenames, history store and settings validation"`

---

### Task 3: DownloadEngine: queue, actions, direct sequential transfer, assemble

**Files:**
- Create: `app/AwesomeDownloader.Core/Backend/DownloadEngine.cs`, `app/AwesomeDownloader.Core.Tests/Backend/EngineFixture.cs`, `app/AwesomeDownloader.Core.Tests/Backend/EngineQueueTests.cs`
- Reference: `core/engine.mjs` (`add`, `reviewDownload`, `action`, `tick`, `throttle`, `downloadUnranged`, `assemble`, `snapshot`, `close`)

**Interfaces:**
- Consumes: Task 1 `Http.*`, Task 2 `Names`, `DownloadState`, `EngineSettings`, `HistoryStore`.
- Produces:
  - `sealed partial class DownloadEngine : IAsyncDisposable`
  - `static Task<DownloadEngine> DownloadEngine.StartAsync(string dataDirectory, string downloadDirectory, ToolPaths tools, TimeSpan? tick = null)`, where the default tick is 500 ms.
  - `JsonElement Snapshot()`: `{downloads, settings}` in the exact shape of `engine.mjs:75`, including `streamProgress` for `kind=="hls"` and `connectionsProgress`.
  - `Task<string[]> AddAsync(JsonElement p)`, `Task<string[]> ReviewAsync(JsonElement p)`, `Task ActionAsync(string id, string action)`, `Task<JsonElement> UpdateSettingsAsync(JsonElement patch)` (returns the snapshot, like JS).
  - `EngineSettings Settings { get; }`, `IReadOnlyList<DownloadState> Downloads { get; }`
  - `event Action? Changed`, `event Action<DownloadState>? Completed`
  - `ValueTask DisposeAsync()`: the port of `close()`. Cancels jobs, awaits them, saves history once. Idempotent.
  - `static StreamProgress StreamProgressOf(IReadOnlyList<SegmentState>)`: port of `core/stream-progress.mjs`.
  - Jobs: `Dictionary<string, (CancellationTokenSource Cts, Task Task)>`. A cancelled job ends `paused` with a null error; any other exception ends `error` with `ex.Message`. One `System.Threading.Timer` drives `Tick`. The engine lock is a single `object _gate`; state mutation and `Tick` run under it, and I/O never runs under it.

- [ ] **Step 1: Write the failing tests.** `EngineFixture` is the port of `fixture()` in `tests/engine.test.mjs:16`: a TestServer with 3 MiB + 37 random bytes, `etag "fixture-1"`, `accept-ranges`, `/plain` (no ranges), `/redirect`, `/missing`, an optional `slow` mode and an `intercept` hook, plus an engine at `tick = 30 ms` in a temp dir. Tests (names follow the JS test titles):
  - `TruncatedSequentialResponseNeverPublishesCompletedFile`: `/plain` cuts the body at 1 MiB → status `error`, and the downloads dir is empty.
  - `NonRangeServerDownloadsSequentiallyAndQueueSurvivesRestart`: `/plain` completes with exact SHA-256 bytes. A second download added with `queueOnly`, and one `scheduledAt` 1 h ahead, are still `paused`/`scheduled` after dispose and restart.
  - `InvalidBatchesFailAtomically`: `urls:["http://ok/a","ftp://x"]` throws and adds nothing; 501 URLs → "Add between 1 and 500 download URLs."
  - `ReviewPromptSupportsLaterAndCancelWithoutTransfer`: `reviewOnly` → `paused`, `needsReview=true`, and zero requests reach the server. Review with `queueOnly` stays paused; cancel → `cancelled`.
  - `CancelingUnstartedReviewNeverRequestsMedia`
  - `RepeatedBrowserClicksReuseOneActiveDownload`: two `AddAsync` calls with `reuseActive:true` and the same URL return the same id. After completion, a third add creates a new id.
  - `ScheduledDownloadsStartWhenDue`: `scheduledAt = now + 200ms` → `scheduled`, then `complete`.
  - `CancelReleasesQueueCapacityAndRemovesPartials`: `maxConcurrent:1` with slow A and queued B. Cancelling A starts B, and `parts/{A}` no longer exists.
  - `GlobalRateCapBoundsThroughput`: `speedLimitKbps:512` on a 3 MiB file takes ≥ 5 s (lower bound only).
  - `RequestCredentialsExcludedFromHistoryAndSnapshot`
  - `CompletedOutputNeverOverwritesExistingFile`: a pre-existing `file.bin` → the output is `file (1).bin`.
- [ ] **Step 2: Run and verify they fail.** `--filter FullyQualifiedName~EngineQueueTests`. Expected: build errors.
- [ ] **Step 3: Implement** queue, actions, settings, throttle and assemble, plus the **single-connection** direct path: `ProbeAsync`, then `DownloadUnrangedAsync` when `!ranges`, or one ranged segment otherwise. Throttle keeps the JS algorithm: a global `rateNext` timestamp advanced by `bytes*1000/(kbps*1024)` ms. `assemble` opens the destination with `FileMode.CreateNew` and loops `" (n)"` up to 10000 times. Each `Changed` raise is wrapped so a throwing subscriber is logged with `Trace.TraceError` and never stops the loop.
- [ ] **Step 4: Run the tests and verify they pass.** Same filter → PASS.
- [ ] **Step 5: Commit.** `git commit -m "feat(core): port download engine queue and sequential transfers"`

---

### Task 4: Segmented transfers, resume and adaptive fallbacks

**Files:**
- Modify: `app/AwesomeDownloader.Core/Backend/DownloadEngine.cs` (`RunDirectAsync`, `TransferAsync`, `DownloadSingleRangedAsync`)
- Create: `app/AwesomeDownloader.Core.Tests/Backend/EngineSegmentTests.cs`
- Reference: `core/engine.mjs:215-356` and `:563-616`, `tests/engine.test.mjs:163-1120`

**Interfaces:**
- Consumes: Task 3's engine internals.
- Produces: no new public API. `TransferAsync(DownloadState d, ProbeInfo info, SegmentState s, string file, IReadOnlyDictionary<string,string> headers, CancellationToken ct, string? url = null, bool allowUnrangedFallback = false)` returns `TransferOutcome`, a closed record hierarchy `Done | Fallback(HttpResponse Response) | RetryWithoutRange`. `Task 5` also uses it for paired tracks.
- `TransferFailure : Exception` with `bool Retryable, TimeSpan? RetryDelay, int? HttpStatus`, the port of `failure()`.
- `Dictionary<string,int> _originConnectionLimits`

The coordinator logic in `run()` (`engine.mjs:269-338`) is the one part where the plan fixes the algorithm, because the tests pin its outcomes:
1. Segment count = `ranges && total > 1 MiB ? min(connectionLimit, ceil(total/512 KiB)) : 1`.
2. Each worker gets a linked CTS. A `Fallback` result keeps the **first** fallback response and cancels every other worker. A `RetryWithoutRange` from the segment starting at 0 cancels the others; from a non-zero start it is recorded in `nonzeroRangeRejections`.
3. On a worker exception that is not a connection-limit failure (403, 429 or 503 with more than one segment), cancel siblings, except the fallback holder, and except worker 0 while no fallback or retry-without-range is known.
4. After all workers settle, decide in this order: fallback → `DownloadUnrangedAsync(response)`; `retryWithoutRange` → unranged GET; "only capacity failures, and the zero segment, or any range, succeeded" → wait max(`RetryDelay`), then `DownloadSingleRangedAsync`, and set the origin limit to 1; non-zero rejections → unranged GET; otherwise rethrow the first non-cancellation failure.

- [ ] **Step 1: Write the failing tests.** Port each JS test by title, using the same server behavior and the same assertions:
  - `ParallelRangedTransfersReconstructExactBytes` (SHA-256 equal, more than one range requested)
  - `PauseThenResumeFromSavedPartialBytes`
  - `RestartRecoversPausedOffsetsFromDiskFiles` (dispose mid-transfer, then restart the engine)
  - `ResumeExplainsRestartWhenFileChanged`: etag changes → `notice == "The file changed on the server; restarted from the beginning."`
  - `ResumeExplainsRestartWhenServerDoesNotSupportRanges`
  - `ServerIgnoringRangesFallsBackToFullResponse` (`/ignore-range`)
  - `Http416OnRangedRequestRetriesAsOnePlainGet`
  - `ConnectionLimitedHostsRestartOnceAndRememberOneConnection`
  - `AdaptiveRestartHonoursFinalRetryAfter`
  - `RangesOnlyFromByteZeroRestartAsOneFullRequest`
  - `RangeRequiredServerRejectsNonzeroStartWith416`
  - `FailedOneConnectionRestartSurfacesHttpError`
  - `CancellingAdaptiveRestartRemovesPartialOutput`
  - `PermanentHttpFailuresOnRangesDoNotRetry` (exactly one request per segment on 404)
  - `Status503WithRetryAfterWaitsThenCompletes`
  - `LongServerCooldownStopsWithoutEarlyRetry`: message "The server requested a longer cooldown. Retry after 120 seconds. Partial data has been kept."
  - `CancelInterruptsRetryAfterWait` (within 1 s)
  - `FullResponseFallbackCompletesWhenSiblingsFail`
  - `FallbackBodyHeldForMissingSiblingIsDestroyedOnDeadline`
  - `CancellingWhileFallbackStreamsLeavesNoCompletedFile`
  - `TruncatedFullResponseFallbackFails`
  - `RestartingMidFallbackDiscardsPartialBody`
  - `PlainFallbackAfterCrossOriginRedirectNeverForwardsCredentials`
  - `FallbackResponseDisposedWhenResettingPartsDirFails` (make `parts/{id}` a read-only file so `Directory.Delete` throws, then assert the server saw the connection closed)
- [ ] **Step 2: Run and verify they fail.** `--filter FullyQualifiedName~EngineSegmentTests` → FAIL.
- [ ] **Step 3: Implement** the coordinator as specified above, plus `TransferAsync`: ranged requests set `Range` and `If-Range`; a mismatched `content-range` → "Server returned an inconsistent byte range."; a non-identity `content-encoding` → "Server ignored identity encoding; refusing to save corrupt ranges."; up to 4 attempts.
- [ ] **Step 4: Run the tests and verify they pass.** Run `EngineSegmentTests` and `EngineQueueTests` → PASS.
- [ ] **Step 5: Commit.** `git commit -m "feat(core): port segmented transfers and adaptive range fallbacks"`

---

### Task 5: HLS, ffmpeg muxing and paired tracks, plus tool fetching

**Files:**
- Create: `app/AwesomeDownloader.Core/Backend/Hls.cs`, `app/AwesomeDownloader.Core/Backend/Media.cs`, `app/AwesomeDownloader.Core/Backend/ToolPaths.cs`
- Create: `scripts/fetch-tools.ps1`
- Create: `app/AwesomeDownloader.Core.Tests/Backend/HlsTests.cs`, `app/AwesomeDownloader.Core.Tests/Backend/MediaTests.cs`
- Reference: `core/hls.mjs`, `core/mux.mjs`, `engine.mjs` `runHls`/`runPairedTracks`, `tests/hls.test.mjs`, `tests/mux.test.mjs`

**Interfaces:**
- Produces:
  - `record ToolPaths(string Ffmpeg, string? YtDlp, string? Deno)`
  - `static HlsPlan Hls.Parse(string text, string baseUrl)`, where `HlsPlan` is either `Variants(IReadOnlyList<HlsVariant>)` or `Media(IReadOnlyList<string> Urls, double Duration, string Extension)`.
  - `static Task<ResolvedHls> Hls.ResolveAsync(string url, IReadOnlyDictionary<string,string> headers, CancellationToken ct)`, where `ResolvedHls(Urls, Duration, Extension, Source, Identity /*sha256 hex of JSON urls*/, ResolvedHls? Audio)`.
  - `static Dictionary<string,string> Hls.ScopedHeaders(headers, string sourceUrl, string targetUrl)`
  - `static Task<string> Media.MuxTracksAsync(string ffmpeg, string dir, int videoCount, int count, CancellationToken ct)`, `static Task<string> Media.ConvertMediaAsync(string ffmpeg, string dir, IReadOnlyList<string> files, string format, CancellationToken ct)`: exact ffmpeg arguments from `core/mux.mjs`, `CreateNoWindow`, and stderr tail 4096 chars in the error message.
  - `scripts/fetch-tools.ps1`: downloads ffmpeg (eugeneware/ffmpeg-static release **b6.0** `ffmpeg-win32-x64` plus its `.LICENSE`/`.README` assets, the same binary `ffmpeg-static@5.3.0` installs today) and **Deno** (latest stable 2.x on the day of implementation, `deno-x86_64-pc-windows-msvc.zip`) into `build/runtime/`. Each artifact has a hard-coded version and SHA-256. Skips work when the files already match. Fails on any hash mismatch.
- Identity hash: `SHA256(JSON.stringify(urls))`. Serialize the string array with `JsonSerializer` (no spaces), so the output is byte-identical to JS for ASCII URLs. That way an HLS download paused under Node resumes under C#.

- [ ] **Step 1: Write the failing tests.**
  - `ParserResolvesVariantsAndSegmentUrls`, `ParserRejectsUnsupportedAndSelectsAudioGroup`: copy the playlists and expected messages from `tests/hls.test.mjs:11-26` ("Encrypted HLS is not supported by this build.", "HLS byte-range playlists are not supported yet.", "Live HLS streams are not supported yet. Choose an on-demand video.").
  - `HlsIdentityMatchesNode`: `Identity` for `["http://a/1.ts","http://a/2.ts"]` equals the hex digest the JS produces (compute it once with Node and paste the literal).
  - `HlsVodDownloadsInParallelResumesAndAssembles`: port of `tests/hls.test.mjs:27`.
  - `DirectAdaptiveTracksMuxToAudibleMp4` and `PairedHlsProducesMp4OrMp3`: port `tests/mux.test.mjs`. Generate fixtures with `ffmpeg -f lavfi`, as the JS does. Assert with `ffmpeg -i` that the output has a video and an audio stream (mp4), or audio only (mp3).
  - `PairedTracksKeepRangedTransfersAndSkipUnrangedFallback`, `PairedTracksMuxFromRangeOnlyServer`: from `engine.test.mjs:163` and `:1120`.
  - `MissingFfmpegReportsReadableError`: `ToolPaths.Ffmpeg` points at a missing file → the download ends `error`, and the message contains "Could not combine video and audio".
- [ ] **Step 2: Fetch tools and run to verify failure.** `scripts/win.sh "./scripts/fetch-tools.ps1; dotnet test app/AwesomeDownloader.slnx -c Release --filter FullyQualifiedName~HlsTests|FullyQualifiedName~MediaTests"` → build errors. Tests find ffmpeg via `build/runtime/ffmpeg.exe` relative to the repo root (walk up to `package.json`, like `AppPaths.RepoRoot`).
- [ ] **Step 3: Implement** `Hls.cs` (parser, resolver and the `partial` `RunHlsAsync` worker pool with `d.Connections` workers, `.receiving`→`.part` rename and 4 attempts) and `Media.cs` (ffmpeg wrappers and `RunPairedTracksAsync`). Wire `m3u8` URL/MIME detection and `audioUrl` into `RunAsync`.
- [ ] **Step 4: Run the tests and verify they pass.** Same command → PASS.
- [ ] **Step 5: Commit.** `git commit -m "feat(core): port HLS, ffmpeg muxing and paired tracks; fetch ffmpeg and deno"`

---

### Task 6: YouTube via yt-dlp + Deno, and SABR mapping

**Files:**
- Create: `app/AwesomeDownloader.Core/Backend/YouTube.cs`, `app/AwesomeDownloader.Core.Tests/Backend/YouTubeTests.cs`
- Modify: `app/AwesomeDownloader.Core/Backend/DownloadEngine.cs` (`AddAsync` SABR mapping, the YouTube branch of `RunAsync`)
- Reference: `core/youtube.mjs`, `tests/youtube.test.mjs`, `engine.mjs:123-137`, `engine.mjs:218-227`

**Interfaces:**
- Produces:
  - `static string? YouTube.YoutubeUrl(string? value)`, `static IReadOnlyList<JsonObject> YouTube.ChoicesFromInfo(JsonElement info, string url)`, `static Exception YouTube.YoutubeError(string raw)`: returns `YouTubeException(message, Code, StatusCode)`, where `Code` is `"YOUTUBE_RATE_LIMIT"` → 429 or `"YOUTUBE_VERIFICATION"` → 422.
  - `sealed class YouTubeService(ToolPaths tools)`: `Task<IReadOnlyList<JsonObject>> FormatsAsync(string url, CancellationToken ct)`, with a 2-minute cache of max 20 entries that also caches failures. At most 2 run concurrently, otherwise it throws "Already checking two videos. Try again shortly.". After a 429 it blocks for 2 minutes. It also has `Task<YoutubeResult> DownloadAsync(...)`. The engine and the bridge share one instance.
  - yt-dlp base arguments: `--ignore-config --no-playlist --no-colors --js-runtimes deno:<tools.Deno> --ffmpeg-location <tools.Ffmpeg>`. When `tools.Deno` is null, omit `--js-runtimes`. When `tools.YtDlp` is null, `FormatsAsync` throws "YouTube support is not included in this build.".
  - `static (string Url, string YoutubeFormat, string OutputFormat) YouTube.MapSabr(JsonElement sabr)`: validates `videoId` (`^[\w-]{11}$`), `audioItag` (integer from 0 to 99999) and an optional `videoItag`, and throws "Invalid YouTube SABR session." otherwise. Returns `("https://www.youtube.com/watch?v=" + videoId, videoItag is null ? $"audio:{audioItag}" : $"{videoItag}+{audioItag}", videoItag is null ? "mp3" : "mp4")`. The rest of the payload is ignored.
- Behavior change (by decision): in `DownloadAsync`, a `formatKey` that is **not** among the choices is passed to `yt-dlp -f` unchanged. Title and duration come from the first choice, and `estimatedSize` is null. This is what lets SABR-mapped itags work. The old message "This YouTube format is no longer available. Refresh the video menu." is still used when the choice list is empty.

- [ ] **Step 1: Write the failing tests.**
  - `RefusalsExplainRateLimitAndVerification`, `ResolverAcceptsOnlyCanonicalShapes`, `FormatsPairAudioCollapseDuplicatesOmitStoryboards`: port `tests/youtube.test.mjs:4-25` with the same `info` JSON and the same expected lists.
  - `StreamProgressUsesMeasuredSegments`: port `tests/youtube.test.mjs:26` against `DownloadEngine.StreamProgressOf`.
  - `SabrPayloadMapsToYtDlpItags`: `AddAsync` with `{url:"https://rr1---sn.googlevideo.com/videoplayback?sabr=1", sabr:{videoId:"dQw4w9WgXcQ", videoItag:137, audioItag:140, formats:[…]}}` → the stored download has `url == "https://www.youtube.com/watch?v=dQw4w9WgXcQ"`, `youtubeFormat == "137+140"`, `outputFormat == "mp4"`. Without `videoItag` → `"audio:140"` and `"mp3"`.
  - `BrowserSabrReuseIdentifiesVideoAndQuality`: two SABR adds with different `serverAbrStreamingUrl` but the same video and itags, both with `reuseActive`, return one id.
  - `YtDlpArgumentsUseDenoRuntime`: a `ToolPaths` whose `YtDlp` is a fake `.cmd` that echoes its args to a file → the args contain `--js-runtimes` and `deno:C:\…\deno.exe`.
- [ ] **Step 2: Run and verify they fail.** `--filter FullyQualifiedName~YouTubeTests` → FAIL.
- [ ] **Step 3: Implement** `YouTube.cs`. Port the process runner `run()` with `Process` and `ArgumentList`: kill the process tree on cancel or timeout (45 s for formats, none for downloads), a 32 MiB stdout cap, a 4000-char stderr tail, and `ADPROGRESS:` line parsing. Then wire `MapSabr` into `AddAsync` before validation, and the YouTube branch into `RunAsync`.
- [ ] **Step 4: Run the tests and verify they pass.** Same filter → PASS.
- [ ] **Step 5: Commit.** `git commit -m "feat(core): port YouTube resolver on yt-dlp with deno; map SABR to itags"`

---

### Task 7: Loopback bridge

**Files:**
- Create: `app/AwesomeDownloader.Core/Backend/Bridge.cs`, `app/AwesomeDownloader.Core.Tests/Backend/BridgeTests.cs`
- Reference: `core/bridge.mjs`, `tests/engine.test.mjs:421` (bridge test)

**Interfaces:**
- Consumes: `DownloadEngine.AddAsync`, `YouTubeService.FormatsAsync`.
- Produces: `sealed class Bridge : IAsyncDisposable`, with `static Task<Bridge> StartAsync(string dataDirectory, int port, Func<JsonElement, Task<string[]>> onDownload, YouTubeService youtube)`, `int Port`, and `DisposeAsync()`. Dispose stops accepting, cancels in-flight requests, and deletes `bridge.json` only if it still holds this instance's token.
- Transport decision: **`TcpListener` on `IPAddress.Loopback`, not `HttpListener`.** `HttpListener` can't bind `127.0.0.1` without a URL ACL and doesn't support port 0. The protocol is a minimal HTTP/1.1 subset: request line plus headers ≤ 16 KiB, read within 10 s; `Content-Length` is required (otherwise 411 `{"error":"Length required."}`); body ≤ 1 MiB (otherwise 413 "Request too large."); whole request ≤ 15 s; every response is sent with `Connection: close`. The only client is our native host.
- Rules ported verbatim: reject a request when any `Origin` is present, or when `Host` ≠ `127.0.0.1:{port}` → 403 "Forbidden origin or host."; the bearer token is compared with `CryptographicOperations.FixedTimeEquals` → 401 "Unauthorized."; `GET /health` → `{ok:true, version:"0.1.0"}`; only `POST /downloads` and `POST /formats` exist (otherwise 404 "Not found."); content-type must start with `application/json` (otherwise 415 "JSON required."). The forwarded payload whitelist is exactly the field list in `bridge.mjs:30`. A `YouTubeException` maps to its 429 or 422 status; anything else → 400.

- [ ] **Step 1: Write the failing tests.**
  - `BridgeRequiresTokenAndRejectsWebOrigins`: no auth → 401; an `Origin: https://evil` header → 403; a wrong `Host` → 403; a correct request → 201 `{ok:true, ids:[…]}`, and `onDownload` received only whitelisted fields (send `directory:"C:\\x"` and assert it's absent).
  - `BridgeJsonHasPortAndHexToken`: the file parses to `{port>0, token matching ^[0-9a-f]{64}$}`.
  - `DisposeRemovesOnlyOwnBridgeJson`: overwrite `bridge.json` with another token, dispose, and the file still exists.
  - `OversizeBodyRejected` (413) and `MissingContentLengthRejected` (411).
  - `PortInUseReportsErrorAndContinues`: hold a `TcpListener` on port N. `StartAsync(port:N)` throws `SocketException`. (Backend-level reporting is asserted in Task 8.)
- [ ] **Step 2: Run and verify they fail.** `--filter FullyQualifiedName~BridgeTests` → FAIL.
- [ ] **Step 3: Implement** `Bridge.cs`. `bridge.json` is written after a successful bind. If the write fails, stop the listener and rethrow.
- [ ] **Step 4: Run the tests and verify they pass.** Same filter → PASS.
- [ ] **Step 5: Commit.** `git commit -m "feat(core): port loopback bridge on TcpListener"`

---

### Task 8: Browser integration, the Backend facade, and switching the app over

**Files:**
- Create: `app/AwesomeDownloader.Core/Backend/BrowserIntegration.cs`, `app/AwesomeDownloader.Core/Backend/Backend.cs`
- Create: `app/AwesomeDownloader.Core.Tests/Backend/BrowserIntegrationTests.cs`, `app/AwesomeDownloader.Core.Tests/Backend/BackendTests.cs`
- Modify: `app/AwesomeDownloader/App.xaml.cs:30,38,67,77,176,225-289`, `app/AwesomeDownloader/Services/AppPaths.cs`, `app/AwesomeDownloader/DownloadForm.cs:19`, and the five windows that call `App.Current.Sidecar` (grep `Sidecar\.`)
- Delete: `app/AwesomeDownloader.Core/SidecarClient.cs`, `app/AwesomeDownloader.Core.Tests/SidecarClientTests.cs`
- Reference: `sidecar/host.mjs`, `desktop/browser-registration.cjs`, `desktop/browser-setup.cjs`, `desktop/browser-extension-state.cjs`, `desktop/extension-store.cjs`, `desktop/resource-copy.cjs`, `tests/sidecar-host.test.mjs`, `integration/browser-*.test.cjs`, `integration/resource-copy.test.cjs`

**Interfaces:**
- Produces:
  - `static class BrowserIntegration`, a direct port. `RegisterBrowserAsync(string browser, string extensionId, IntegrationContext ctx)` writes the registry key with `Microsoft.Win32.Registry.CurrentUser` instead of `reg.exe`, and keeps the backup-file behavior. `ConnectInstalledBrowsersAsync(IntegrationContext ctx, bool includeSetupState)`, `ReadProfileAsync(string profileDir)`, `FindBrowserExecutable(string browser, Func<string,string?> env)`, `OpenBrowser`, `OpenExtensionStore`, `CopyIfChanged(string src, string dst)`, and `const string ExtensionId`, `StoreUrl`. `IntegrationContext(string DataDirectory, string IntegrationRoot, string? LocalAppData, string? RoamingAppData, Func<string,string,IntegrationContext,Task>? Register = null)`: the last parameter is the test seam that JS passed as `register`.
  - `record BackendOptions(string DataDir, string DownloadDir, string AppExe, bool Packaged, string ResourcesRoot, ToolPaths Tools, int BridgePort = 17843, bool ImportLegacyHistory = false, string? LocalAppData = null, string? RoamingAppData = null)`. The AppData overrides exist for test isolation (followups §1b): **tests must always set them** to temp dirs.
  - `sealed class BackendHost : IAsyncDisposable` (not `Backend`: the namespace is `AwesomeDownloader.Core.Backend`)
    - `static Task<BackendHost> StartAsync(BackendOptions o)`: port of `host.mjs:72-137`: legacy import (opt-in, `FileMode.CreateNew`, ignores missing or existing files), engine start, bridge start (on failure raise `ErrorReported("Browser connection unavailable", msg)` **after** the first subscriber can see it, so queue it until `UiReady`), copy integration resources when packaged, write `integration/desktop-launch.json` `{executable, args:["--browser-download"]}`, the first browser scan, and a 15 s rescan timer.
    - `Task<JsonElement> CallAsync(string method, object? parameters = null, CancellationToken ct = default)`: serializes `parameters` with Web options into a `JsonElement` and dispatches to the handler table in `host.mjs:154-183`. Unknown method → `SidecarException`-equivalent `BackendException("Unknown method: x")`. Results are serialized back to a `JsonElement`. Keep it `Task`-returning so the UI's `await` sites don't change.
    - `Task<T> CallAsync<T>(...)`, `Task<Settings> UpdateSettingsAsync(object patch)`: the same contract as `SidecarClient`.
    - `event Action<Snapshot>? Changed`, `event Action<CompletedDownload>? Completed`, `event Action<string>? OpenProgressRequested`, `event Action<SidecarError>? ErrorReported`. Keep the `SidecarError` record name to avoid churning `Protocol.cs`.
    - `Task ShutdownAsync(TimeSpan timeout)`: runs bridge dispose and engine dispose **concurrently** (followups §1b fix), releases parked bridge requests, and returns after both finish or the timeout passes.
  - `AppPaths.BackendOptions()` replaces `AppPaths.SidecarLaunch()`. Packaged = `{base}/runtime/ffmpeg.exe` exists. Packaged paths: ffmpeg and deno in `{base}/runtime/`, yt-dlp at `{base}/app/vendor/yt-dlp.exe` (null if missing), `ResourcesRoot = {base}/app`. Dev paths: the repo's `build/runtime/` and `vendor/`, and `ResourcesRoot` = the repo root.

- [ ] **Step 1: Write the failing tests.**
  - The browser-integration ports, with the same fixture profile trees as the JS tests and temp `LocalAppData`/`RoamingAppData`: `DistinctNativeHostRootsExceptOperaSharesChrome`, `DiscoveryConnectsEveryChromiumBrowserAndProfile`, `PublishedExtensionDiscoveredButDisabledIgnored`, `FirefoxAddonRegistersFixedIdentity`, `StoreInstallsConnectWithoutLegacyState`, `RemovedTombstoneOverridesStalePreferences`, `BrowserSetupUsesInternalExtensionsAddress`, `BrowserDiscoveryHandlesPerUserAndSystemLocations`, `ColdStartDoesNotOverwriteIdenticalRunningConnector`. Registry writes go to `HKCU\Software\AwesomeDownloaderTests\{guid}`; add an internal `RegistryRoot` override, and delete the key in teardown.
  - `BackendTests` (ports of `tests/sidecar-host.test.mjs`):
    - `SnapshotAnswersAndShellActionsRejected`: `CallAsync("action", {id, action:"open"})` → "This action is handled by the desktop app."
    - `LegacyHistoryIgnoredWithoutFlag`, `LegacyHistoryImportedWithFlag`, `LegacyHistoryNeverOverwritesExisting`
    - `BridgeDownloadsWaitForUiReadyThenOpenProgress`: a bridge POST doesn't complete until `CallAsync("uiReady")`; then `OpenProgressRequested` fires with the new id.
    - `DownloadCompletesAndRaisesCompleted`
    - `ShutdownRemovesBridgeJson`
    - `ShutdownWithPendingBridgeDownloadRejectsIt` (the bridge caller gets a non-2xx response)
    - `ShutdownDoesNotWaitForSlowBridgeRequest`: a fake `/formats` that blocks 45 s → `ShutdownAsync(5s)` returns in under 6 s, and history was saved.
    - `ChangedSubscriberExceptionDoesNotStopOthers`
    - `PortInUseReportsErrorAndContinues`: `ErrorReported` fires with title "Browser connection unavailable", and `add` still works.
- [ ] **Step 2: Run and verify they fail.** `--filter FullyQualifiedName~BrowserIntegrationTests|FullyQualifiedName~BackendTests` → FAIL.
- [ ] **Step 3: Implement** `BrowserIntegration.cs` and `Backend.cs`. **Drop the old code paths:** no `native-host.cmd`, no `runtime-path.txt`, no `prepareNativeHost` csc compile. `RegisterBrowser` now requires `integration/native-host.exe` to exist under `IntegrationRoot` (prebuilt by Task 9); `fs.access` becomes `File.Exists`, with the error "The browser connector is missing: {path}".
- [ ] **Step 4: Switch the app over.** In `App.xaml.cs`, `Sidecar` becomes `Backend`, typed `Backend`. `StartSidecarAsync` becomes `StartBackendAsync` (awaits `Backend.StartAsync(AppPaths.BackendOptions())`, then subscribes the same four events through `Post`). Delete `OnSidecarExited` and the "Restart service" dialog, because there is no process left to exit. Wrap `StartBackendAsync` failures in the existing "could not start" message box. In each window, replace `App.Current.Sidecar.` with `App.Current.Backend.` and change nothing else.
- [ ] **Step 5: Run the full .NET suite and build the app.** `scripts/win.sh "dotnet build app/AwesomeDownloader.slnx -c Release; dotnet test app/AwesomeDownloader.slnx -c Release"`. Expected: 0 warnings, all tests pass. `SidecarClientTests` is gone, and the other existing tests (`AddForm`, `Format`, `ProgressPolicy`, `SemVer`, `StartupRegistration`, `UpdateChecker`) still pass.
- [ ] **Step 6: Smoke-run the app.** `scripts/win.sh "$env:AWESOME_DOWNLOADER_DATA_DIR=\"$env:TEMP\ad-smoke\"; dotnet run --project app/AwesomeDownloader -c Release"`. Add a direct URL and confirm it completes. Open Browser integration and confirm the list renders. Quit and confirm `bridge.json` is gone from the smoke dir.
- [ ] **Step 7: Commit.** `git commit -m "feat(app): run the download backend in-process; remove SidecarClient"`

---

### Task 9: Native host as a NativeAOT exe

**Files:**
- Create: `app/AwesomeDownloader.NativeHost/AwesomeDownloader.NativeHost.csproj`, `app/AwesomeDownloader.NativeHost/Program.cs`, `app/AwesomeDownloader.NativeHost/NativeHost.cs`
- Create: `app/AwesomeDownloader.Core.Tests/NativeHostTests.cs` (add a `ProjectReference` to the NativeHost project)
- Modify: `app/AwesomeDownloader.slnx`
- Delete: `integration/native-host.cjs`, `integration/NativeHostLauncher.cs`, `integration/native-host.test.cjs`
- Reference: `integration/native-host.cjs`, `integration/native-host.test.cjs`

**Interfaces:**
- Produces:
  - csproj settings: `OutputType=Exe`, `AssemblyName=native-host`, `PublishAot=true`, `InvariantGlobalization=true`, and `IsAotCompatible=true`. No reference to Core: its trim and reflection warnings would fail AOT under `TreatWarningsAsErrors`.
  - `static class NativeHost`, with:
    - `static IEnumerable<JsonObject> Decode(Stream input)`: 4-byte LE length framing, max 1 MiB. Throws "Native message size is invalid.", "Truncated native message." or "Native message must be an object.".
    - `static byte[] Encode(JsonNode value)`
    - `static JsonObject SanitizeRequest(JsonObject message)`: a verbatim port of `sanitizeRequest` and `sanitizeSabr`, including the bounded SABR checks. The SABR payload is still validated and forwarded; the backend maps it in Task 6.
    - `static BridgeConfig ReadBridge(string? configPath)`: default `%USERPROFILE%\.awesome-downloader\bridge.json`.
    - `static Task<JsonObject> SubmitAsync(JsonObject payload, BridgeConfig config, CancellationToken ct)`: timeouts are 55 s for formats and 15 s otherwise, and URLs and control characters are redacted in error text.
    - `static Task RunAsync(Stream input, Stream output, string? configPath, string launchConfigDir)`: serial processing with a 32-message queue cap. Connection refused or a missing `bridge.json` → launch the app from `desktop-launch.json` (detached), then retry 40×250 ms.
  - JSON is built only with `JsonNode`/`JsonObject`/`JsonDocument` (AOT-safe, no reflection serialization).

- [ ] **Step 1: Write the failing tests.** Port each test in `integration/native-host.test.cjs`, using the same inputs and the same expected messages:
  - `FormatDiscoveryRestrictedToYouTubeWatchPages`
  - `DefaultBridgeLocationIsUserProfile`
  - `OneClickIntentOnlyForExplicitBoolean`
  - `FramingAcceptsFragmentationAndMultipleMessages`
  - `FramingRejectsOversizeAndTruncated`
  - `FramingRejectsPrimitivesAndArrays`
  - `RequestValidationRestrictsUrlFilenamesActionsFields`
  - `DesktopHandoffAuthenticatesSendsFieldsRequiresAcceptance`: run against a real `Bridge` from Task 7, started in-test.
  - `CapturedRequestContextAllowsOnlyBoundedHeaders`
  - `SabrHandoffAcceptsOnlyBoundedGoogleVideoSession`
- [ ] **Step 2: Run and verify they fail.** `--filter FullyQualifiedName~NativeHostTests` → FAIL.
- [ ] **Step 3: Implement** `NativeHost.cs`, plus `Program.cs` = `await NativeHost.RunAsync(Console.OpenStandardInput(), Console.OpenStandardOutput(), null, AppContext.BaseDirectory)`. Diagnostics go to stderr only.
- [ ] **Step 4: Run the tests and verify they pass, then confirm the AOT publish.** `scripts/win.sh "dotnet test app/AwesomeDownloader.slnx -c Release --filter FullyQualifiedName~NativeHostTests; dotnet publish app/AwesomeDownloader.NativeHost -c Release -o integration"`. Expected: tests PASS, the publish produces `integration\native-host.exe` (about 3–6 MB) with 0 AOT warnings. NativeAOT links with MSVC `link.exe` and cannot cross-compile from Linux/WSL (Microsoft docs: "Native AOT does not support cross-OS compilation"), so this publish always runs on the Windows side via `scripts/win.sh`. The Windows dev machine already has VS 2022 Build Tools with `VC.Tools.x86.x64` (checked 2026-12-02), and `windows-latest` CI has it. Add a `vswhere -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64` check to `scripts/setup-windows.ps1` that prints an install hint if it's missing.
- [ ] **Step 5: End-to-end check.** In the Task 8 smoke run, with the published exe present, use Browser integration → Brave/Chrome → connect, then send a download from the extension. It should appear in the app.
- [ ] **Step 6: Commit.** `git commit -m "feat(integration): native host as a NativeAOT exe; drop node relay and csc compile"`

---

### Task 10: Packaging, installer and CI

**Files:**
- Modify: `scripts/package.ps1`, `build/installer.nsi`, `.github/workflows/test.yml`, `.github/workflows/release.yml` (wherever it calls `fetch-node.ps1` or `node.exe`), `scripts/setup-windows.ps1`, `.gitignore`
- Delete: `scripts/fetch-node.ps1`

**Interfaces:**
- Consumes: `scripts/fetch-tools.ps1` (Task 5), the NativeHost project (Task 9), the `AppPaths.BackendOptions()` layout (Task 8).
- Produces the staged layout that `AppPaths` expects:
  ```
  staging/AwesomeDownloader.exe (+ .NET/WinAppSDK files)
  staging/runtime/ffmpeg.exe, deno.exe
  staging/app/extension/…, staging/app/integration/native-host.exe, staging/app/vendor/yt-dlp.exe (optional)
  staging/licenses/ FFmpeg-LICENSE.txt, FFmpeg-BUILD.txt, Deno-LICENSE.txt, dotnet-*, WindowsAppSDK-*, H.NotifyIcon-LICENSE.txt
  ```

- [ ] **Step 1: Update `package.ps1`.** Remove the node fetch, the `npm ci` retry loop, the `node_modules` license copies, `Node-LICENSE.txt`, `googlevideo-LICENSE.txt` and `ffmpeg-static-LICENSE.txt`. Add: `fetch-tools.ps1`; copy `build/runtime/{ffmpeg,deno}.exe` to `staging/runtime`; `dotnet publish app/AwesomeDownloader.NativeHost -c Release -o staging/app/integration`; copy only `extension/` into `staging/app` (strip `*.test.cjs`); copy the license files. `scripts/release-metadata.mjs` now runs with `node` from `PATH`, since Node is a dev/CI tool. Fail with "node not found on PATH (needed for release metadata)" if it's missing.
- [ ] **Step 2: Update `installer.nsi`.** Remove the old `$INSTDIR\app\node_modules`, `$INSTDIR\app\core`, `$INSTDIR\app\sidecar`, `$INSTDIR\app\desktop` and `$INSTDIR\runtime\node.exe` on install (`RMDir /r` for each folder, and `Delete` for the file). Keep the stdin-EOF grace `Sleep 2000`, because upgrades from the Node-sidecar build still need it. Update the comment at line 72 to say it applies to builds ≤ the last Node-sidecar release.
- [ ] **Step 3: Update CI `test.yml`.**
  - `test` job: unchanged (setup-node, `npm ci`, `npm test`). It now runs only the extension tests and the remaining Node tests (Task 11).
  - `dotnet` job: replace `fetch-node.ps1` and the npm steps with `./scripts/fetch-tools.ps1`, then `dotnet test`.
  - `installer` job: add `actions/setup-node` with the same pin as the `test` job, replace the `build/runtime/node.exe --test …` step with `node --test tests/installer-arguments.test.mjs`, and keep `AWESOME_REQUIRE_NSIS: '1'`.
- [ ] **Step 4: Update `.gitignore`.** Remove the `integration/runtime-path.txt` and `integration/native-host.cmd` lines, which are no longer generated. Keep `integration/native-host.exe`, `integration/desktop-launch.json` (still written in dev) and `build/runtime/`.
- [ ] **Step 5: Build the installer.** `scripts/win.sh "./scripts/package.ps1 -Version 0.2.0-dev"`. Expected: `release\Awesome-Downloader-Setup.exe`, `latest.yml` and `SHA256SUMS.txt` exist, `staging\runtime\node.exe` does **not** exist, and `staging\app\integration\native-host.exe` does. Then `scripts/win.sh "$env:AWESOME_REQUIRE_NSIS='1'; node --test tests/installer-arguments.test.mjs"` → PASS.
- [ ] **Step 6: Commit.** `git commit -m "build: ship ffmpeg, deno and the AOT native host instead of node"`

---

### Task 11: Delete the Node backend and update docs

**Files:**
- Delete: `core/`, `sidecar/`, `desktop/`, `tests/engine.test.mjs`, `tests/hls.test.mjs`, `tests/http-*.test.mjs`, `tests/mux.test.mjs`, `tests/sabr.test.mjs`, `tests/sidecar-*.test.mjs`, `tests/youtube.test.mjs`, `integration/browser-*.test.cjs`, `integration/resource-copy.test.cjs`
- Modify: `package.json` (`dependencies` → remove `ffmpeg-static` and `googlevideo`; `scripts.test` → `node --test tests/*.test.mjs extension/*.test.cjs`), `package-lock.json` (regenerate), `THIRD-PARTY.md`, `README.md`, `docs/CONTRIBUTOR-START-HERE.md`, `docs/INSTALL.md`, `docs/superpowers/followups/2026-12-01-winui3-shell.md` (add "SABR port deferred: see next plan")

- [ ] **Step 1: Check references before deleting.** Run `git grep -n "core/\|sidecar/\|desktop/\|native-host.cjs" -- ':!docs/superpowers/plans'` and confirm every remaining hit is in a file this task edits.
- [ ] **Step 2: Delete and edit** the files listed above. In `THIRD-PARTY.md`: remove Node.js, googlevideo and ffmpeg-static (npm wrapper); add Deno (MIT) and keep FFmpeg (GPL build notice, unchanged binary).
- [ ] **Step 3: Run every suite.** `npm ci && npm test` (WSL) → PASS: only `manifest-references`, `installer-arguments` (skips without NSIS), `release-metadata` and `extension/*.test.cjs` remain. Then `scripts/win.sh "dotnet test app/AwesomeDownloader.slnx -c Release"` → PASS.
- [ ] **Step 4: Verify that Node is gone from the product.** `git grep -n "node.exe" -- ':!docs' ':!tests' ':!.github'` → no hits outside the installer's upgrade cleanup lines.
- [ ] **Step 5: Commit.** `git commit -m "chore: remove the Node backend; Node is now dev-only for extension tests"`

---

## Out of scope (next plans)

- **SABR port** (`googlevideo` → C#: UMP framing, `VideoPlaybackAbrRequest` protos via Google.Protobuf, the SabrStream loop, PO-token reuse). Until it lands, SABR picks use yt-dlp, which is more exposed to YouTube 429s and bot checks, and can't download session-only videos.
- Release gates in `docs/superpowers/followups/2026-12-01-winui3-shell.md` §1 (version bump, VM upgrade test). The VM upgrade test must now also cover upgrading **from the Node-sidecar build**.
