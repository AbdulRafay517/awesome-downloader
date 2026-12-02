namespace AwesomeDownloader.Core.Backend;

// What a transfer ended with: the range is saved, the server answered a range with its full 200 body
// (the caller now owns and must dispose Response), or the server rejected the range with 416.
internal abstract record TransferOutcome
{
    private TransferOutcome() { }
    public sealed record Done : TransferOutcome;
    public sealed record Fallback(HttpResponse Response) : TransferOutcome;
    public sealed record RetryWithoutRange : TransferOutcome;
}

public sealed partial class DownloadEngine
{
    // Origins that only tolerate one connection; guarded by _gate because every job reads and writes it.
    private readonly Dictionary<string, int> _originConnectionLimits = [];

    private static bool IsConnectionLimit(Exception e) => e is TransferFailure { HttpStatus: 403 or 429 or 503 };

    // Port of the run() coordinator (engine.mjs:239-338).
    private async Task DownloadSegmentsAsync(DownloadState d, ProbeInfo info, string dir, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var origin = new Uri(info.Url).GetLeftPart(UriPartial.Authority);
        List<SegmentState> segments;
        lock (_gate)
        {
            var limit = Math.Min(_settings.Connections, _originConnectionLimits.GetValueOrDefault(origin, _settings.Connections));
            var count = info.Ranges && info.Total > 1024 * 1024 ? (int)Math.Min(limit, (info.Total.Value + 512 * 1024 - 1) / (512 * 1024)) : 1;
            if (d.Segments.Count == 0)
                d.Segments = [.. Enumerable.Range(0, count).Select(i => new SegmentState
                {
                    Start = info.Total is { } t ? t * i / count : 0,
                    End = info.Total is { } u ? u * (i + 1) / count - 1 : null,
                })];
            segments = d.Segments;
        }
        for (var i = 0; i < segments.Count; i++)
        {
            var file = Path.Combine(dir, $"{i}.part");
            var size = File.Exists(file) ? new FileInfo(file).Length : 0;
            var s = segments[i];
            if (s.End is not null && size > s.End - s.Start + 1) throw new InvalidOperationException("Partial file is larger than its segment. Remove and re-add this download.");
            lock (_gate) s.Downloaded = size;
        }
        lock (_gate)
        {
            d.Downloaded = segments.Sum(s => s.Downloaded);
            d.Connections = segments.Count;
            d.Status = "downloading";
        }
        await PersistAsync();
        RaiseChanged();

        var workers = segments.Select(_ => CancellationTokenSource.CreateLinkedTokenSource(ct)).ToArray();
        var sync = new object();
        var successful = new HashSet<int>();
        var nonzeroRangeRejections = new HashSet<int>();
        HttpResponse? fallback = null;
        var fallbackIndex = -1;
        var retryWithoutRange = false;

        // Cancel outside `sync`: token callbacks can resume other workers inline.
        void CancelAll(Func<int, bool> spare) { for (var j = 0; j < workers.Length; j++) if (!spare(j)) workers[j].Cancel(); }

        async Task Worker(int i)
        {
            var s = segments[i];
            var alreadyComplete = s.End is not null && s.Downloaded == s.End - s.Start + 1;
            try
            {
                var result = await TransferAsync(d, info, s, Path.Combine(dir, $"{i}.part"), headers, workers[i].Token, d.Url, true);
                HttpResponse? discard = null;
                var cancelOthers = false;
                lock (sync)
                {
                    switch (result)
                    {
                        case TransferOutcome.Fallback f when fallback is not null: discard = f.Response; break;
                        case TransferOutcome.Fallback f: fallback = f.Response; fallbackIndex = i; cancelOthers = true; break;
                        case TransferOutcome.RetryWithoutRange when s.Start == 0: retryWithoutRange = true; cancelOthers = true; break;
                        case TransferOutcome.RetryWithoutRange: nonzeroRangeRejections.Add(i); break;
                        default: if (!alreadyComplete) successful.Add(i); break;
                    }
                }
                discard?.Dispose();
                if (cancelOthers) CancelAll(j => j == i);
            }
            catch (Exception e)
            {
                // Capacity-style rejections in a multi-connection round are retried by the coordinator after
                // the others finish; do not turn them into sibling cancellations first.
                if (segments.Count > 1 && IsConnectionLimit(e)) throw;
                int held;
                bool preserveFirst;
                lock (sync) { held = fallbackIndex; preserveFirst = i > 0 && !retryWithoutRange; }
                // Never cancel the worker whose full 200 response is kept, and keep the first request alive
                // while it may still return one.
                if (held >= 0) CancelAll(j => j == i || j == held);
                else CancelAll(j => j == i || (preserveFirst && j == 0));
                throw;
            }
        }

        var tasks = segments.Select((_, i) => Worker(i)).ToArray();
        await Task.WhenAll(tasks).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        // A sibling cancelled by the coordinator is never the real failure (JS skips AbortError).
        var failures = tasks.Select((t, i) => (Task: t, Aborted: t.IsCanceled || (workers[i].IsCancellationRequested && t.Exception?.InnerException is not TransferFailure)))
            .Where(x => !x.Task.IsCompletedSuccessfully).ToList();
        foreach (var w in workers) w.Dispose();

        // Workers have settled; their locals are final.
        if (fallback is not null) { await DownloadUnrangedAsync(d, dir, headers, fallback, d.Url, ct); return; }
        var capacityFailuresOnly = failures.All(x => !x.Aborted && IsConnectionLimit(x.Task.Exception!.InnerException!));
        var zeroSegment = segments.FindIndex(s => s.Start == 0);
        var restartSingleRange = (failures.Count > 0 || nonzeroRangeRejections.Count > 0) && capacityFailuresOnly &&
            (nonzeroRangeRejections.Count > 0 ? successful.Contains(zeroSegment) : successful.Count > 0);
        if (retryWithoutRange) await DownloadUnrangedAsync(d, dir, headers, null, d.Url, ct);
        else if (restartSingleRange)
        {
            var requested = failures.Select(x => (x.Task.Exception!.InnerException as TransferFailure)?.RetryDelay ?? TimeSpan.Zero).DefaultIfEmpty().Max();
            if (requested > TimeSpan.Zero) await Task.Delay(requested, ct);
            ct.ThrowIfCancellationRequested();
            await DownloadSingleRangedAsync(d, info, dir, headers, ct);
            lock (_gate) _originConnectionLimits[origin] = 1;
        }
        else if (nonzeroRangeRejections.Count > 0) await DownloadUnrangedAsync(d, dir, headers, null, d.Url, ct);
        else if (failures.Count > 0) await (failures.Find(x => !x.Aborted).Task ?? failures[0].Task);
    }

    private async Task DownloadSingleRangedAsync(DownloadState d, ProbeInfo info, string dir, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        DeleteDirectory(dir);
        Directory.CreateDirectory(dir);
        var segment = new SegmentState { Start = 0, End = info.Total - 1 };
        lock (_gate)
        {
            d.Segments = [segment];
            d.Downloaded = 0;
            d.Connections = 1;
        }
        await PersistAsync();
        RaiseChanged();
        switch (await TransferAsync(d, info, segment, Path.Combine(dir, "0.part"), headers, ct, d.Url, true))
        {
            case TransferOutcome.Fallback f: await DownloadUnrangedAsync(d, dir, headers, f.Response, d.Url, ct); break;
            case TransferOutcome.RetryWithoutRange: await DownloadUnrangedAsync(d, dir, headers, null, d.Url, ct); break;
        }
    }

    // Port of transfer() (engine.mjs:563-616). Only direct-file callers opt into the unranged fallback outcomes.
    private async Task<TransferOutcome> TransferAsync(DownloadState d, ProbeInfo info, SegmentState segment, string file, IReadOnlyDictionary<string, string> headers,
        CancellationToken ct, string? url = null, bool allowUnrangedFallback = false)
    {
        url ??= d.Url;
        var expected = segment.End - segment.Start + 1;
        if (expected is not null && segment.Downloaded == expected) { await using (new FileStream(file, FileMode.Append)) { } return new TransferOutcome.Done(); }
        for (var attempt = 0; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var ranged = info.Ranges && info.Total is not null;
                if (!ranged && segment.Downloaded > 0)
                {
                    lock (_gate) { d.Downloaded -= segment.Downloaded; segment.Downloaded = 0; }
                    await File.WriteAllBytesAsync(file, [], ct);
                }
                var start = segment.Start + segment.Downloaded;
                var h = new Dictionary<string, string>(headers);
                if (ranged)
                {
                    h["range"] = $"bytes={start}-{segment.End}";
                    if (info.Validator is not null) h["if-range"] = info.Validator;
                }
                var response = await Http.SendAsync(url, HttpMethod.Get, h, ct);
                // If-Range can legitimately turn a range request into a full 200 response; hand its body over.
                if (allowUnrangedFallback && ranged && response.Status == 200) return new TransferOutcome.Fallback(response);
                using (response)
                {
                    if (allowUnrangedFallback && ranged && response.Status == 416) return new TransferOutcome.RetryWithoutRange();
                    if ((ranged && response.Status != 206) || (!ranged && response.Status != 200))
                    {
                        var status = response.Status;
                        throw new TransferFailure($"Server returned HTTP {status}{(ranged ? " instead of a byte range" : "")}.", Http.TransientStatus(status),
                            status is 429 or 503 ? Http.RetryAfter(response.Headers.GetValueOrDefault("retry-after"), DateTimeOffset.UtcNow) : null, status);
                    }
                    if (ranged)
                    {
                        var m = ContentRangeRe().Match(response.Headers.GetValueOrDefault("content-range") ?? "");
                        if (!m.Success || long.Parse(m.Groups[1].Value) != start || long.Parse(m.Groups[2].Value) != segment.End || long.Parse(m.Groups[3].Value) != info.Total)
                            throw new TransferFailure("Server returned an inconsistent byte range.");
                    }
                    if (response.Headers.GetValueOrDefault("content-encoding") is { } encoding && encoding != "identity")
                        throw new TransferFailure("Server ignored identity encoding; refusing to save corrupt ranges.");
                    await using (var output = new FileStream(file, FileMode.Append, FileAccess.Write, FileShare.Read, 81920, true))
                        await CopyBodyAsync(d, segment, response, output, expected, "Server sent more bytes than requested.", ct);
                }
                if (expected is not null && segment.Downloaded != expected) throw new IOException("Connection ended before the segment finished.");
                return new TransferOutcome.Done();
            }
            catch (Exception e) when (!ct.IsCancellationRequested && e is not TransferFailure { Retryable: false })
            {
                var requested = (e as TransferFailure)?.RetryDelay;
                // Never shorten the server's requested cooldown; long waits release the job slot instead.
                if (requested > TimeSpan.FromSeconds(60))
                    throw new TransferFailure($"The server requested a longer cooldown. Retry after {Math.Ceiling(requested.Value.TotalSeconds)} seconds. Partial data has been kept.");
                if (attempt == 3) throw;
                await Task.Delay(requested ?? TimeSpan.FromMilliseconds(250 * (1 << attempt)), ct);
            }
        }
    }
}
