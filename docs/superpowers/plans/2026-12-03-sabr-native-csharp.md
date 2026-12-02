# Native C# SABR Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Download the browser-captured YouTube SABR session natively in C#, with no Node and no `googlevideo`. yt-dlp is kept only as the fallback when no usable session exists.

**Architecture:** Vendor `googlevideo`'s `.proto` files and compile them to internal C# with `Grpc.Tools`. Port the VOD subset of `SabrStream` as three small units: the UMP part reader, session/format normalization, and the request loop. The loop POSTs a `VideoPlaybackAbrRequest`, reads UMP parts, appends finished segments to `0.part`/`1.part`, and repeats until every selected track reaches its `endSegmentNum`. The engine runs it in place of yt-dlp whenever a download carries an in-memory session, then reuses `Media.MuxTracksAsync`/`ConvertMediaAsync` and `AssembleAsync`.

**Tech Stack:** .NET 10 (`net10.0-windows10.0.19041.0`), `Google.Protobuf` 3.36.2, `Grpc.Tools` 2.86.0 (build only), xUnit v3, ffmpeg (`build/runtime/ffmpeg.exe`).

**Spec:** There is no separate spec. This plan implements the user's request ("port SABR to native C# instead of using node to avoid bloat"). That is the "SABR port" deferred in `docs/superpowers/plans/2026-12-02-backend-to-csharp.md:431`. The behavior reference is `googlevideo@5.0.1`: `src/core/SabrStream.ts`, `src/core/UmpReader.ts`, `src/utils/{formatUtils,mediaCapabilityUtils,Track,TrackCollection,SabrSegmentBuffer,urlUtils}.ts` at tag `googlevideo-v5.0.1` (https://github.com/LuanRT/googlevideo/tree/googlevideo-v5.0.1). The deleted Node glue is in `git show e5abcdd^:core/sabr.mjs`, `git show e5abcdd^:core/engine.mjs` (`runSabr`, lines 538–561) and `git show e5abcdd^:tests/sabr.test.mjs`.

## Global Constraints

- Code is edited in WSL. Every `dotnet` command runs through `scripts/win.sh "<command>"`. In a worktree, set `WIN_ROOT` so it mirrors to its own Windows folder.
- `app/Directory.Build.props` applies everywhere: `TreatWarningsAsErrors=true`, `Nullable` enabled. Generated proto code must also build with 0 warnings.
- No Node, npm or `googlevideo` in the product. The extension (`extension/`) and the native host (`app/AwesomeDownloader.NativeHost/`) are **not** changed. The payload shape they send today is the contract.
- All new types are `internal`, and generated protos use `Access="Internal"`. Tests reach them through the existing `InternalsVisibleTo`.
- The SABR session (stream URL, ustreamer config, PO token) is never persisted or shown in a snapshot. It lives on `DownloadState` as a `[JsonIgnore]` property.
- The scope is VOD only. Live/premiere broadcasts, SSAP ad cuepoints, PO-token minting and player-response reload are out of scope (see the end of this plan).
- User-facing error text is plain English with no URLs or tokens.
- Before Task 1, take the SonarQube baseline as the user's global instructions require. After Task 4, re-scan, diff, and clear every new issue before the final commit.

## Review Focus

1. **Expired or rejected session.** A user clicks a SABR quality from a tab that was open for hours, so the `expire` URL has passed and the server returns 403 or a `SABR_ERROR`. Expected: the download fails fast (no 10× retry storm) with a notice, and **Retry** then succeeds through yt-dlp. The tests go in Task 3 (`ForbiddenAndSabrErrorFailWithoutRetry`) and Task 4 (`SabrFailureFallsBackToYtDlpOnRetry`).
2. **App restarted with a queued SABR download.** The session was not persisted. Expected: after restart, the download runs through yt-dlp at the same itags with no crash or "missing session" error. The test goes in Task 4 (`RestartedSabrDownloadUsesYtDlp`).
3. **Pause, then resume a SABR download.** SABR is not resumable. Expected: the resumed run starts clean, and stale part bytes never end up in the output. The test goes in Task 4 (`SabrDownloadMuxesNativelyWithoutYtDlp` seeds a junk `0.part` first).
4. **The server pushes segments we did not ask for** (another itag, another video id, a duplicate segment, or a short segment). Expected: they are ignored and never written into a track file. The test goes in Task 3 (`ForeignDuplicateAndShortSegmentsAreDropped`).
5. **Cancel while waiting on a slow response.** Expected: pause or cancel returns within about 2 s and the connection is dropped. The test goes in Task 3 (`CancellationStopsPromptly`).

---

## File Structure

```
app/AwesomeDownloader.Core/
  AwesomeDownloader.Core.csproj      + Google.Protobuf, Grpc.Tools, <Protobuf Include="Protos\**\*.proto" ...>
  Protos/                            vendored verbatim from googlevideo-v5.0.1/protos (misc/, video_streaming/) + LICENSE
  Backend/Ump.cs                     UMP part reader (port of UmpReader.ts)
  Backend/SabrSession.cs             SabrFormat, SabrSession.Parse (port of normalizeSabrSession + buildSabrFormat), SabrCapabilities
  Backend/Sabr.cs                    SabrStream.DownloadAsync request loop + DownloadEngine.RunSabrAsync (partial, like Media.cs/Hls.cs)
  Backend/DownloadState.cs           + [JsonIgnore] internal SabrSession? Sabr
  Backend/DownloadEngine.cs          AddAsync attaches the session; RunAsync dispatches to RunSabrAsync
app/AwesomeDownloader.Core.Tests/Backend/
  UmpTests.cs, SabrSessionTests.cs, SabrStreamTests.cs, SabrEngineTests.cs
  TestServer.cs                      + request body capture
THIRD-PARTY.md, README.md:32, docs/superpowers/followups/2026-12-01-winui3-shell.md:15
```

---

### Task 1: Vendored protos and the UMP reader

**Files:**
- Create: `app/AwesomeDownloader.Core/Protos/**` (vendored), `app/AwesomeDownloader.Core/Backend/Ump.cs`, `app/AwesomeDownloader.Core.Tests/Backend/UmpTests.cs`
- Modify: `app/AwesomeDownloader.Core/AwesomeDownloader.Core.csproj`

**Interfaces:**
- Produces:
  - Generated internal types in namespaces `VideoStreaming` and `Misc` (protoc's default for packages `video_streaming`/`misc`). Examples: `VideoPlaybackAbrRequest`, `ClientAbrState`, `StreamerContext` (+ `StreamerContext.Types.ClientInfo`, `.Types.SabrContext`), `BufferedRange`, `MediaCapabilities`, `MediaHeader`, `FormatInitializationMetadata`, `NextRequestPolicy`, `SabrError`, `SabrRedirect`, `SabrContextUpdate`, `SabrContextSendingPolicy`, `StreamProtectionStatus`, `ReloadPlaybackContext`, `UMPPartId`, `Misc.FormatId`, `Misc.FormatXTags`, `TimeRange`.
  - `internal static class Ump`:
    - `const int MaxPartBytes = 64 * 1024 * 1024`
    - `static IAsyncEnumerable<(int Type, byte[] Payload)> ReadPartsAsync(Stream body, CancellationToken ct)`: yields every complete part in order. Ends cleanly when EOF lands on a part boundary. Throws `IOException("The YouTube stream ended mid-part.")` on EOF inside a header or payload, and `InvalidDataException("Invalid YouTube stream part.")` when a size exceeds `MaxPartBytes`.
  - Test helper `internal static byte[] UmpTests.Part(int type, ReadOnlySpan<byte> payload)`: encodes a part using the smallest varint width. Later test tasks use it to build fake responses.

UMP varint (from `UmpReader.ts`). The first byte `b1` picks the width: `<0x80` → 1 byte (`b1`); `<0xC0` → 2 bytes (`(b1&0x3f) | b2<<6`); `<0xE0` → 3 bytes (`(b1&0x1f) | b2<<5 | b3<<13`); `<0xF0` → 4 bytes (`(b1&0x0f) | b2<<4 | b3<<12 | b4<<20`); otherwise 5 bytes (`b1` is ignored, then a little-endian `uint32`). A part is `varint type, varint size, size bytes`.

- [ ] **Step 1: Vendor the protos.**
  ```bash
  mkdir -p app/AwesomeDownloader.Core/Protos
  curl -fsSL https://codeload.github.com/LuanRT/googlevideo/tar.gz/refs/tags/googlevideo-v5.0.1 \
    | tar -xz -C app/AwesomeDownloader.Core/Protos --strip-components=2 googlevideo-googlevideo-v5.0.1/protos
  curl -fsSL https://raw.githubusercontent.com/LuanRT/googlevideo/googlevideo-v5.0.1/LICENSE -o app/AwesomeDownloader.Core/Protos/LICENSE
  find app/AwesomeDownloader.Core/Protos -name '*.proto' | wc -l   # expect 40
  ```
  Do not edit the files. If one fails to compile, record it under "Deviations" in the task report instead of patching it silently.
- [ ] **Step 2: Wire the codegen in `AwesomeDownloader.Core.csproj`.** Add `PackageReference Google.Protobuf 3.36.2` and `Grpc.Tools 2.86.0` with `PrivateAssets="all"`. Add `<Protobuf Include="Protos\**\*.proto" ProtoRoot="Protos" GrpcServices="None" Access="Internal" />`. Re-check both versions on nuget.org first and keep the newest stable that is at least two weeks old.
- [ ] **Step 3: Write the failing tests** in `UmpTests.cs`:
  - `VarIntsDecodeEveryWidth`: one stream of five parts whose types use each width, with payloads `[1]…[5]`. The expected types are `5` (bytes `05`), `129` (`81 02`), `8227` (`C3 01 01`), `1048577` (`E1 00 00 01`) and `16909060` (`F0 04 03 02 01`). Assert the yielded `(Type, Payload)` list equals these.
  - `PartsSplitAcrossReads`: the same bytes through a `Stream` wrapper whose `ReadAsync` returns 1 byte per call → an identical list.
  - `TruncatedPartThrows`: `Part(21, [1,2,3])` minus its last byte → `IOException` with the exact message above. An empty stream → zero parts, no throw.
  - `OversizedPartIsRejected`: header type 21 with size `MaxPartBytes + 1` → `InvalidDataException`.
  - `ProtosRoundTrip`: `new VideoPlaybackAbrRequest { StreamerContext = new() { PoToken = ByteString.CopyFrom(7,8,9) } }`, then `ToByteArray()`, then `Parser.ParseFrom(...)` → `StreamerContext.PoToken` equals `[7,8,9]`. This proves the codegen is wired.
- [ ] **Step 4: Run to verify failure.** `scripts/win.sh "dotnet test app/AwesomeDownloader.slnx -c Release --filter FullyQualifiedName~UmpTests"`. Expected: a build error (`Ump` not defined). The proto types should already resolve.
- [ ] **Step 5: Implement `Ump.ReadPartsAsync`.** Read into a growable buffer and parse whole parts out of it. Part payloads are copied into their own `byte[]`.
- [ ] **Step 6: Run to verify pass.** Same command → PASS, 0 warnings.
- [ ] **Step 7: Commit.** `git add app/AwesomeDownloader.Core app/AwesomeDownloader.Core.Tests/Backend/UmpTests.cs && git commit -m "feat(core): vendor googlevideo protos and add UMP part reader"`

---

### Task 2: Session and format normalization

**Files:**
- Create: `app/AwesomeDownloader.Core/Backend/SabrSession.cs`, `app/AwesomeDownloader.Core.Tests/Backend/SabrSessionTests.cs`

**Interfaces:**
- Consumes: the generated protos (Task 1).
- Produces:
  - `internal sealed record SabrFormat(int Itag, ulong LastModified, string? Xtags, string MimeType, int Width, int Height, int Fps, int Bitrate, int AudioChannels, string? AudioTrackId, long ContentLength, long ApproxDurationMs, double? TargetDurationSec, bool IsDrc, bool IsVb, bool IsHdr, string? CodecCode)` with `Misc.FormatId FormatId => new() { Itag = Itag, LastModified = LastModified, Xtags = Xtags ?? "" }` (leave `Xtags` unset when null) and `string Key => $"{Itag}:{Xtags}"`.
  - `internal sealed record SabrSession(string VideoId, Uri StreamUrl, ByteString UstreamerConfig, StreamerContext.Types.ClientInfo Client, ByteString? PoToken, SabrFormat? Video, SabrFormat Audio)` with:
    - `static SabrSession? Parse(JsonElement sabr)`: returns `null` when `serverAbrStreamingUrl` is absent (the caller then uses the yt-dlp mapping). Otherwise it validates fully and throws on the first failure.
    - `int EnabledTrackTypes => Video is null ? 1 : 0` (`AUDIO_ONLY` = 1, `VIDEO_AND_AUDIO` = 0).
  - `internal static class SabrCapabilities { static MediaCapabilities? Build(SabrFormat? video, SabrFormat audio) }`.

`Parse` rules. Each is checked in this order and fails with the message from the Node original:
1. `videoId` matches `^[\w-]{11}$`, else "Invalid YouTube SABR session.".
2. `serverAbrStreamingUrl` is https, host `googlevideo.com` or `*.googlevideo.com`, path `/videoplayback`, query `sabr=1`, no user info, else "Invalid YouTube SABR URL.".
3. `videoPlaybackUstreamerConfig` is a non-empty string of at most 131072 chars, else "Missing YouTube streaming configuration.". Decode it as base64 that also accepts `-`/`_` and missing padding (`base64ToU8`).
4. `formats` is an array of 1–150, else "Missing YouTube SABR formats.".
5. Audio: the candidates have `itag == audioItag`, a mime starting with `audio/mp4` (case-insensitive), `!isDrc` and `!isVb`. Pick the first with `audioTrack.audioIsDefault`, else the first without `audioTrack`, else the first. If there is none → "The selected YouTube audio track is unavailable.".
6. Video (only when `videoItag` is present): the first with `itag == videoItag` and a mime starting with `video/mp4`, else "The selected YouTube video track is unavailable.".
7. `requestBody` (optional): a base64 string of at most 350000 chars decoding to 1–262144 bytes, else "Invalid YouTube SABR request context.". If `VideoPlaybackAbrRequest.Parser.ParseFrom` throws → "The captured YouTube SABR request context is unreadable.".
8. Client: start from the payload's `clientInfo` (`clientName` defaults to 1, `clientVersion` to ""). Then copy each field the seed's `StreamerContext.ClientInfo` has set over it (`Hl`, `DeviceMake`, `DeviceModel`, `ClientName`, `ClientVersion`, `OsName`, `OsVersion`). `PoToken` = the seed's `StreamerContext.PoToken` when non-empty, else null.

`SabrFormat` from a raw format is a port of `buildSabrFormat`. Numbers come from the camelCase JSON the extension sends. `lastModified`, `contentLength` and `approxDurationMs` are digit strings, and missing means 0. `xtags` is URL-decoded, then base64-decoded as in rule 3, then parsed as `Misc.FormatXTags`. `drc=1`/`vb=1` there also set `IsDrc`/`IsVb`. `IsHdr` is true when `colorInfo.transferCharacteristics` contains `SMPTEST2084` or `ARIB_STD_B67`. `CodecCode` comes from `CODEC_CODES[itag]`.

`SabrCapabilities` is a verbatim port of `CODEC_CODES`, `AUDIO_CODECS`, `SPATIAL_AUDIO_CODECS`, `VIDEO_CODECS`, `buildAudioCapability`, `buildVideoCapability` and `buildMediaCapabilities` (with `isSurroundSupported = true`) from `src/utils/mediaCapabilityUtils.ts` at the tag. Use `FrozenDictionary` tables. These are data tables, so copy them as they are without pruning.

- [ ] **Step 1: Write the failing tests** in `SabrSessionTests.cs`:
  - `CapturedRequestSuppliesClientIdentityAndPoToken`: port `tests/sabr.test.mjs` test 1. Encode the seed with `VideoPlaybackAbrRequest`, using `ClientName = 1`, `ClientVersion = "2.20261022.00.00"` and `PoToken = [7,8,9]`. Assert `Client.ClientVersion == "2.20261022.00.00"`, `PoToken` bytes are `[7,8,9]` and `Audio.Itag == 140`.
  - `OneDefaultAudioVariantAndOneVideoSurvive`: port test 2. With the dubbed, DRC and default variants of itag 140 plus video 137, assert `Audio.AudioTrackId == "default"`, `!Audio.IsDrc` and `Audio.ContentLength + Video!.ContentLength == 1000`.
  - `MissingStreamUrlMeansNoSession`: `{videoId, audioItag:140}` → `null`.
  - `InvalidSessionsExplainWhy`: a `[Theory]` over each rule above with a payload that breaks only that rule → the exact message. The URL cases are `http://`, `evil.com`, `/other` and `sabr=0`.
  - `CapabilitiesDescribeSelectedTracks`: for video 137 (`height:1080`, `width:1920`, `fps:30`) and audio 140 (`audioChannels:2`) → `VideoFormatCapabilities[0].VideoCodec == 2`, `MaxHeight == 1080`, `AudioFormatCapabilities.Count == 1` with `NumChannels == 2`, and `HdrModeBitmask == 3`. An audio itag that is not in `CODEC_CODES` gives no audio capability.
- [ ] **Step 2: Run to verify failure.** `--filter FullyQualifiedName~SabrSessionTests` → build error.
- [ ] **Step 3: Implement** `SabrSession.cs`.
- [ ] **Step 4: Run to verify pass.** Same filter → PASS.
- [ ] **Step 5: Commit.** `git commit -m "feat(core): normalize browser SABR sessions and media capabilities"`

---

### Task 3: The SABR request loop

**Files:**
- Create: `app/AwesomeDownloader.Core/Backend/Sabr.cs`, `app/AwesomeDownloader.Core.Tests/Backend/SabrStreamTests.cs`
- Modify: `app/AwesomeDownloader.Core.Tests/Backend/TestServer.cs` (`TestRequest` gains `byte[] Body`, read via `content-length` after the header block; empty when absent)

**Interfaces:**
- Consumes: `Ump.ReadPartsAsync`, `SabrSession`, `SabrFormat`, `SabrCapabilities.Build`, `Http.Client`, `Http.ValidUrl`.
- Produces:
  - `internal sealed class SabrFatalException(string message) : InvalidOperationException(message)`: never retried.
  - `internal static class SabrStream`:
    - `static Task<double> DownloadAsync(SabrSession session, IReadOnlyDictionary<string, string> headers, string? videoPath, string audioPath, Func<int, int, CancellationToken, ValueTask> onSegment, CancellationToken ct, TimeSpan? stallAfter = null)`: returns the duration in seconds, `max(Video?.ApproxDurationMs, Audio.ApproxDurationMs) / 1000`. `onSegment(itag, bytes, ct)` is awaited after each finished segment is appended to its file. `stallAfter` defaults to 30 s. Tests pass something small.

Loop (port of `SabrStream.setupStreaming`/`fetchAndProcess` for VOD). Keep per-track state for video and audio: the `Misc.FormatId` once initialized, `EndSegmentNum`, a `HashSet<int>` of completed segment numbers, and the first/last non-init segment's `(Num, StartMs, EndMs)`. Also keep `playerTimeMs = 0`, `requestNumber = 0`, the last `NextRequestPolicy`, `contexts: Dictionary<int, SabrContextUpdate>`, `active: HashSet<int>`, `rejections = 0`, `lastProgress = now`, `stalls = 0`, `url = session.StreamUrl`.
1. Repeat until every enabled track has `EndSegmentNum > 0` and has completed `EndSegmentNum`.
2. Stall check: if `now - lastProgress > stallAfter`, then `stalls++` and `lastProgress = now`. At 3, throw `SabrFatalException("The YouTube stream stopped making progress.")`.
3. Wait `NextRequestPolicy.BackoffTimeMs` if it is set.
4. Up to 11 attempts. A retryable failure waits `min(500·2^(attempt-1), 5000)` ms: `HttpRequestException`, `IOException`, `InvalidDataException`, the 30 s idle-read timeout, and any non-2xx except 401/403/404/410. Those four statuses throw `SabrFatalException("YouTube refused this browser session (HTTP {status}).")`. On a network exception, when `getNextFallbackUrl` (port from `urlUtils.ts`: `fvip`, `mn`, `fallback_count`) gives a host, switch `url` to it. When attempts run out, rethrow the last error.
5. Request: POST `url` with the query `rn={requestNumber++}` set (replace an existing `rn`). Headers: the caller's `headers` plus `content-type: application/x-protobuf`, `accept: application/vnd.yt-ump` and `accept-encoding: identity`. Body: a `VideoPlaybackAbrRequest` with:
   - `ClientAbrState`: `PlayerTimeMs`; `ElapsedWallTimeMs`, `TimeSinceLastSeek` and `TimeSinceLastActionMs` = ms since start; `BandwidthEstimate` = 0.9 × bytes/s of the previous response body excluding its first read, 0 before any; `AudioTrackId`; `DrcEnabled = Audio.IsVb ? false : Audio.IsDrc`; `EnableVoiceBoost = Audio.IsVb`; `MediaCapabilities`; `StickyResolution = Video?.Height`; `Visibility = 2`; `EnableSabrHostFallback = true`; `ClientViewportIsFlexible = false`; `SupportsChangeType = false`; `EnabledTrackTypesBitfield`.
   - `BufferedRanges`: one per track that has a summary, with `FormatId`, `StartTimeMs`, `DurationMs = lastEnd - firstStart`, `StartSegmentIndex`, `EndSegmentIndex` and `TimeRange { StartTicks = StartTimeMs, DurationTicks = DurationMs, Timescale = 1000 }`.
   - `InitializationFormatIds`: the initialized tracks, video first.
   - `SelectedAudioFormatIds = [Audio.FormatId]` and `SelectedVideoFormatIds = [Video.FormatId]` (when there is video).
   - `VideoPlaybackUstreamerConfig`.
   - `StreamerContext { ClientInfo, PoToken, PlaybackCookie = NextRequestPolicy.PlaybackCookie, SabrContexts = contexts whose type is active, UnsentSabrContexts = the other types }`.
6. A 2xx response must have `content-type: application/vnd.yt-ump`, else `IOException`. Read the parts with a 30 s idle timeout per read, and handle them by type:
   - `SABR_ERROR` → `SabrFatalException($"YouTube refused the stream ({type} {code}).")`.
   - `FORMAT_INITIALIZATION_METADATA` with a matching `VideoId` and a `FormatId` whose key equals a selected format's `Key` → initialize that track (`FormatId`, `EndSegmentNum`) once.
   - `MEDIA_HEADER` (matching video id and initialized track; segment number is 0 for init segments, else `SegmentNum`; skip when already completed) → pending[`HeaderId`] = a new segment buffer. Its start is `StartMs`, else `TimeRange.StartTicks`/`Timescale` floored. Its duration is `DurationMs`, else the ticks ceiling, else `TargetDurationSec·1000` for non-init. When none of those apply → `SabrFatalException("YouTube sent a segment without a duration.")`.
   - `MEDIA`: byte 0 is the header id and the rest is appended to that pending buffer.
   - `MEDIA_END`: byte 0 is the header id. If `SegmentLengthBytes > 0` and the received length differs, drop the segment. Otherwise append it to the track's file, mark it completed, update first/last, `await onSegment(itag, length, ct)`, and set `lastProgress = now, stalls = 0` for non-init segments.
   - `NEXT_REQUEST_POLICY` → store it.
   - `SABR_REDIRECT` with a URL → `url = new Uri(Http.ValidUrl(...))`.
   - `SABR_CONTEXT_UPDATE` with a type and a non-empty value → skip when `WritePolicy == KeepExisting` and the type is already known; otherwise store it, and add the type to `active` when `SendByDefault`.
   - `SABR_CONTEXT_SENDING_POLICY` → apply `StartPolicy` (add to active), `StopPolicy` (remove from active) and `DiscardPolicy` (remove from contexts).
   - `STREAM_PROTECTION_STATUS` with status 3 → `rejections++`. When `rejections >= (MaxRetries > 0 ? MaxRetries : 5)` → `SabrFatalException("YouTube rejected this browser session. Play the video in the browser for a moment, then download again.")`.
   - `RELOAD_PLAYER_RESPONSE` → `SabrFatalException("YouTube asked for a fresh session. Reopen the video in the browser and download again.")`.
   - Any other type is ignored.
7. After the body ends: `playerTimeMs = min over initialized tracks of lastEnd`, or 0 if any initialized track has no summary. This is `TrackCollection.buffered`.

Track files are opened once with `FileMode.Create` and appended in completion order. When `videoPath` is null, only the audio track is selected.

- [ ] **Step 1: Capture request bodies in `TestServer`.** Existing tests must still pass: `--filter FullyQualifiedName~Backend` → PASS.
- [ ] **Step 2: Write the failing tests** in `SabrStreamTests.cs`. Helpers: `Session(string serverUrl, bool video = false)` builds a `SabrSession` directly (video id `wLdZWyLOJCI`; audio 140 `audio/mp4`, `LastModified = 1`, `ApproxDurationMs = 10000`; optional video 137). `Segment(headerId, itag, num, startMs, bytes, init = false)` returns the `MEDIA_HEADER` + `MEDIA` + `MEDIA_END` parts (via `UmpTests.Part`). The server answers by request count, with `content-type: application/vnd.yt-ump`.
  - `AudioOnlyStreamWritesSegmentsInOrderAndStops`. Request 1 → FIM(140, `EndSegmentNum = 2`), init `"INIT"`, seg 1 `"aaa"` (0–5000 ms), and `NEXT_REQUEST_POLICY { PlaybackCookie = [9] }`. Request 2 → seg 2 `"bbb"` (5000–10000). Assert:
    - the file is `"INITaaabbb"`;
    - there were exactly 2 requests, with paths containing `rn=0` and `rn=1`;
    - request 2's body parses with `ClientAbrState.PlayerTimeMs == 5000`, `StreamerContext.PlaybackCookie == [9]`, `BufferedRanges[0].FormatId.Itag == 140` and `EndSegmentIndex == 1`;
    - request 1's body has `EnabledTrackTypesBitfield == 1` and `SelectedVideoFormatIds` empty;
    - `onSegment` totals 10 bytes;
    - the result is `10.0`.
  - `VideoAndAudioFillSeparateFiles`: both tracks, each with init and a segment, `EndSegmentNum = 1`, in one response. Each file holds only its own bytes. `EnabledTrackTypesBitfield == 0`.
  - `ForeignDuplicateAndShortSegmentsAreDropped`: request 1 sends seg 1 (correct), seg 1 again with other bytes, a segment for itag 251, a header with `VideoId = "otherVideo1"`, and seg 2 with `SegmentLengthBytes = 5` but 3 bytes. Request 2 sends a correct seg 2. The file is `INIT + seg1 + seg2` only.
  - `ForbiddenAndSabrErrorFailWithoutRetry`: (a) 403 → `SabrFatalException` "YouTube refused this browser session (HTTP 403).", 1 request. (b) a `SABR_ERROR { Type = "sabr.malformed_config", Code = 1 }` part → "YouTube refused the stream (sabr.malformed_config 1).", 1 request.
  - `TransientFailureRetries`: request 1 → 503, request 2 → the full stream. The download completes after 2 requests.
  - `RedirectSwitchesUrl`: request 1 has a seg and `SABR_REDIRECT { Url = server + "/moved?sabr=1" }`. Request 2's path starts with `/moved`.
  - `AttestationRejectionAndReloadAreFatal`: (a) every response has `STREAM_PROTECTION_STATUS { Status = 3, MaxRetries = 2 }` → the rejection message after 2 requests. (b) `RELOAD_PLAYER_RESPONSE` → the fresh-session message.
  - `StallFails`: every response is only a `NEXT_REQUEST_POLICY`. With `stallAfter: 50ms` → "The YouTube stream stopped making progress.".
  - `CancellationStopsPromptly`: the server writes the head, then waits 30 s. Cancel after 200 ms → `OperationCanceledException` within 2 s.
- [ ] **Step 3: Run to verify failure.** `--filter FullyQualifiedName~SabrStreamTests` → build error.
- [ ] **Step 4: Implement** `SabrStream` in `Sabr.cs`. Use `Http.Client.SendAsync(..., HttpCompletionOption.ResponseHeadersRead, ct)` with a `ByteArrayContent` body. Do not follow HTTP redirects: SABR moves through `SABR_REDIRECT`, and a 3xx falls into the retryable non-2xx path.
- [ ] **Step 5: Run to verify pass.** Same filter → PASS. Then `--filter FullyQualifiedName~Backend` → PASS.
- [ ] **Step 6: Commit.** `git commit -m "feat(core): native SABR request loop over UMP"`

---

### Task 4: Engine wiring, yt-dlp fallback, docs, and end-to-end check

**Files:**
- Modify: `app/AwesomeDownloader.Core/Backend/DownloadState.cs`, `DownloadEngine.cs` (`AddAsync` ~152–208, `RunAsync` ~386–393), `Sabr.cs` (add `partial class DownloadEngine` with `RunSabrAsync`), `YouTube.cs:86` (comment), `app/AwesomeDownloader.Core.Tests/Backend/YouTubeTests.cs` (`BrowserSabrReuseIdentifiesVideoAndQuality`), `MediaTests.cs` (make `Ffmpeg` `internal static`), `THIRD-PARTY.md`, `README.md:32`, `docs/superpowers/followups/2026-12-01-winui3-shell.md:15`
- Create: `app/AwesomeDownloader.Core.Tests/Backend/SabrEngineTests.cs`

**Interfaces:**
- Consumes: `SabrSession.Parse`, `SabrStream.DownloadAsync`, `SabrFatalException`, `Media.MuxTracksAsync(ffmpeg, dir, 1, 2, ct)`, `Media.ConvertMediaAsync(ffmpeg, dir, files, "mp3", ct)`, `AssembleAsync(d, dir, ct, [output], true)`, `ThrottleAsync(bytes, ct)`, `YouTube.MapSabr` (unchanged).
- Produces:
  - `DownloadState`: `[JsonIgnore] internal SabrSession? Sabr { get; set; }`
  - `DownloadEngine`: `private async Task RunSabrAsync(DownloadState d, SabrSession session, CancellationToken ct)`

Behavior:
- `AddAsync` keeps calling `MapSabr` first, so the stored `Url`, `YoutubeFormat` and `OutputFormat` and the `reuseActive` identity are unchanged. It also calls `SabrSession.Parse` and sets `Sabr` on the single added download.
- `RunAsync` checks `if (d.Sabr is { } s) { await RunSabrAsync(d, s, ct); return; }` before the YouTube branch.
- `RunSabrAsync` ports Node's `runSabr`:
  - Delete and recreate the parts dir.
  - Set `Kind = "sabr"`, `Resumable = false` and `Downloaded = 0`.
  - `Total` = the sum of `ContentLength` when every selected track's length is > 0, else null.
  - `Segments` = one per track (video first) with `End = ContentLength - 1` or null. `Connections` = the track count. `Status = "downloading"`.
  - Files are `0.part` (video) and then `1.part` (audio), or only `0.part` for audio.
  - `onSegment` awaits `ThrottleAsync(bytes, ct)`, then adds the bytes to `d.Downloaded` and that track's segment under `_gate`.
  - If `SabrStream` throws and `ct` was not cancelled, set under `_gate` `d.Sabr = null` and `d.Notice = "The browser's YouTube session stopped working; Retry downloads this video with yt-dlp instead."`, then rethrow.
  - Then `Status = "assembling"`. Video → `MuxTracksAsync`. Audio → `ConvertMediaAsync(..., "mp3")`.
  - When `!ExplicitFilename`, `Filename = Names.SafeFilename($"{VideoId}.{OutputFormat}")`. Set `Category` to Audio or Video and `Duration` to the result.
  - `Total = Downloaded =` the output length, with one done segment. Finally `AssembleAsync(d, dir, ct, [output], true)`.

- [ ] **Step 1: Write the failing tests** in `SabrEngineTests.cs`. Reuse `EngineFixture`, `FakeYtDlp`, `MediaTests.Ffmpeg` and the Task 3 UMP helpers.
  - `SabrSessionAttachesOnlyWhenComplete`:
    - A full payload (googlevideo URL, `videoPlaybackUstreamerConfig: "AQID"`, formats 137/140, `queueOnly`) → `d.Sabr` is not null, `Url` is the watch URL and `YoutubeFormat == "137+140"`.
    - A payload without `serverAbrStreamingUrl` → `d.Sabr` is null.
    - Neither the `Snapshot()` JSON nor `downloads.json` contains `"AQID"` or `googlevideo`.
  - `SabrDownloadMuxesNativelyWithoutYtDlp`:
    - Use ffmpeg lavfi (as in `MediaTests` lines 144–145) to make a 1 s `video.mp4` and `audio.m4a`.
    - The fake server sends one response: FIM for both, each file's first 64 bytes as its init segment and the rest as segment 1 (`EndSegmentNum = 1`).
    - Engine tools are `ToolPaths(Ffmpeg, null, null)`, so there is no yt-dlp.
    - Add with `queueOnly`, set `d.Sabr = d.Sabr! with { StreamUrl = new(server + "/videoplayback?sabr=1") }`, write junk bytes to `<parts>/<id>/0.part`, then call `ActionAsync(id, "resume")`.
    - Expect `complete`, `Kind == "sabr"`, `Filename == "wLdZWyLOJCI.mp4"`, `Category == "Video"`, and the output file exists with `d.Total` equal to its length.
  - `SabrFailureFallsBackToYtDlpOnRetry`: the server answers 403. The tools use `FakeYtDlp`. The download goes to `error` with the notice above and `Sabr == null`. After `ActionAsync(id, "retry")` it is `complete` with `Kind == "youtube"`, and `fake.Args()` contains `-f 137+140`.
  - `RestartedSabrDownloadUsesYtDlp`: add a full session with `queueOnly`, dispose the engine, and start a new `DownloadEngine` on the same `StateDir` with `FakeYtDlp`. The reloaded download has `Sabr == null`. After resume it completes with `Kind == "youtube"`.
  - Update `BrowserSabrReuseIdentifiesVideoAndQuality` (YouTubeTests.cs:82): its payload now counts as a full session, so add `formats` with 137, 136 and 140 (`video/mp4`/`audio/mp4`). Its assertions stay the same.
- [ ] **Step 2: Run to verify failure.** `--filter FullyQualifiedName~SabrEngineTests|FullyQualifiedName~YouTubeTests` → FAIL/build error.
- [ ] **Step 3: Implement** the `DownloadState`, `AddAsync`, `RunAsync` and `RunSabrAsync` changes. Replace the comments at `YouTube.cs:86` and `DownloadEngine.cs:152` with: "SABR sessions download natively (Sabr.cs); this mapping is the yt-dlp fallback when no session is usable."
- [ ] **Step 4: Run the whole suite.** `scripts/win.sh "dotnet test app/AwesomeDownloader.slnx -c Release"` → PASS, 0 warnings. `npm test` (WSL) → PASS, since the extension and native host are unchanged.
- [ ] **Step 5: Docs.**
  - `THIRD-PARTY.md`: add Google.Protobuf (BSD-3-Clause) and the googlevideo protocol definitions (MIT, vendored in `app/AwesomeDownloader.Core/Protos`).
  - `README.md:32`: native SABR is now implemented, with yt-dlp as the fallback.
  - The followups line 15: mark the port done and list the out-of-scope items below.
- [ ] **Step 6: Real-world smoke** (this is the only check against live YouTube):
  1. `scripts/win.sh "./scripts/package.ps1 -Version 0.2.0-dev"`, then install, or run the dev build.
  2. In Brave, play a public video for a few seconds, then pick a 1080p SABR entry from the extension menu.
  3. While it downloads, `Get-Process yt-dlp -ErrorAction SilentlyContinue` returns nothing.
  4. The row shows two connections and live progress.
  5. The finished MP4 plays with audio.
  6. Repeat with an audio-only (MP3) pick.
  7. Confirm `staging\runtime` contains no `node.exe`.
  8. Record the release-size delta (expected: about +0.5 MB for `Google.Protobuf.dll`).
- [ ] **Step 7: Run the SonarQube re-scan and diff** against the Task 1 baseline. Fix every new issue.
- [ ] **Step 8: Commit.** `git commit -m "feat(core): download browser SABR sessions natively; yt-dlp is the fallback"`

---

## Out of scope (next plans, only when a real need shows up)

- **Live and premiere broadcasts.** That means heartbeat, broadcast-id checks, live-edge start and `stripDuplicateInit`. The extension only offers SABR for VOD today.
- **SSAP ad cuepoints** (`CUEPOINT_LIST` → `SsapPlaybackInfos`). Add them if ad-stitched videos stall at an ad boundary.
- **PO-token minting and player-response reload.** These need a JS/BotGuard runtime, which is the bloat this plan removes. Today they fail fast and fall back to yt-dlp.
- **Resumable SABR.** That would mean persisting track snapshots across pauses, as Node's `snapshot` option did. Pause currently restarts the SABR download, as it did in Node.
