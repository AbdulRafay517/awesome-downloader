using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace AwesomeDownloader.Core.Backend;

// Port of core/mux.mjs.
public static class Media
{
    public static async Task<string> MuxTracksAsync(string ffmpeg, string dir, int videoCount, int count, CancellationToken ct)
    {
        foreach (var (name, start, end) in new[] { ("video", 0, videoCount), ("audio", videoCount, count) })
            await ConcatAsync(Path.Combine(dir, name + ".track"), [.. Enumerable.Range(start, end - start).Select(i => Path.Combine(dir, $"{i}.part"))], ct);
        var output = Path.Combine(dir, "combined.mp4");
        await RunFfmpegAsync(ffmpeg, ["-nostdin", "-v", "error", "-y", "-protocol_whitelist", "file,pipe", "-i", Path.Combine(dir, "video.track"),
            "-protocol_whitelist", "file,pipe", "-i", Path.Combine(dir, "audio.track"), "-map", "0:v:0", "-map", "1:a:0", "-c", "copy", "-movflags", "+faststart", output],
            "Could not combine video and audio", ct);
        return output;
    }

    public static async Task<string> ConvertMediaAsync(string ffmpeg, string dir, IReadOnlyList<string> files, string format, CancellationToken ct)
    {
        if (format is not ("mp4" or "mp3")) throw new InvalidOperationException("Unsupported output format.");
        var source = Path.Combine(dir, "conversion-source.track");
        await ConcatAsync(source, files, ct);
        var output = Path.Combine(dir, "converted." + format);
        string[] codec = format == "mp3"
            ? ["-map", "0:a:0", "-vn", "-c:a", "libmp3lame", "-q:a", "2"]
            : ["-map", "0:v:0", "-map", "0:a:0?", "-c", "copy", "-movflags", "+faststart"];
        await RunFfmpegAsync(ffmpeg, ["-nostdin", "-v", "error", "-y", "-protocol_whitelist", "file,pipe", "-i", source, .. codec, output],
            $"Could not create {format.ToUpperInvariant()}", ct);
        return output;
    }

    private static async Task ConcatAsync(string target, IReadOnlyList<string> files, CancellationToken ct)
    {
        await using var output = new FileStream(target, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true);
        foreach (var file in files)
        {
            await using var input = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, true);
            await input.CopyToAsync(output, ct);
        }
    }

    internal static async Task RunFfmpegAsync(string ffmpeg, string[] args, string failure, CancellationToken ct, Action<int>? onStarted = null)
    {
        var info = new ProcessStartInfo(ffmpeg) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
        foreach (var arg in args) info.ArgumentList.Add(arg);
        Process process;
        try { process = Process.Start(info)!; }
        catch (Win32Exception e) { throw new InvalidOperationException($"{failure}: {e.Message}", e); }
        using (process)
        {
            ChildJob.Shared.Assign(process);
            onStarted?.Invoke(process.Id);
            var stderr = TailAsync(process.StandardError, 4096);
            try { await process.WaitForExitAsync(ct); }
            catch (OperationCanceledException)
            {
                await KillAsync(process, stderr);
                throw;
            }
            var error = await stderr;
            if (process.ExitCode != 0) throw new InvalidOperationException($"{failure}: {(error.Length > 0 ? error : $"media process exited {process.ExitCode}")}");
        }
    }

    // Kills the whole tree and waits for it, then observes the readers before the process (and its pipes) is disposed.
    internal static async Task KillAsync(Process process, params Task[] readers)
    {
        try { process.Kill(entireProcessTree: true); }
        catch (InvalidOperationException) { /* Already exited. */ }
        await process.WaitForExitAsync(CancellationToken.None);
        try { await Task.WhenAll(readers); }
        catch (Exception e) when (e is IOException or ObjectDisposedException) { }
    }

    // Keeps only the last `limit` characters, like the JS `(error + chunk).slice(-limit)`.
    internal static async Task<string> TailAsync(StreamReader reader, int limit)
    {
        var tail = new StringBuilder();
        var buffer = new char[4096];
        for (int n; (n = await reader.ReadAsync(buffer)) > 0;)
        {
            tail.Append(buffer, 0, n);
            if (tail.Length > limit) tail.Remove(0, tail.Length - limit);
        }
        return tail.ToString();
    }
}

public sealed partial class DownloadEngine
{
    // Port of runPairedTracks (engine.mjs:511-537).
    private async Task RunPairedTracksAsync(DownloadState d, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        string[] urls = [d.Url, d.AudioUrl!];
        var trackHeaders = urls.Select(url => Hls.ScopedHeaders(headers, d.Url, url)).ToArray();
        var infos = await Task.WhenAll(urls.Select((url, i) => Http.ProbeAsync(url, trackHeaders[i], ct)));
        var dir = Path.Combine(_partsDirectory, d.Id);
        Directory.CreateDirectory(dir);
        // Direct adaptive tracks are separate files; concatenating them corrupts MP4.
        List<SegmentState> segments = [.. infos.Select(i => new SegmentState { Start = 0, End = i.Total - 1 })];
        lock (_gate)
        {
            d.Kind = "paired";
            d.Resumable = false;
            d.Downloaded = 0;
            d.Total = infos.All(i => i.Total is not null) ? infos.Sum(i => i.Total) : null;
            d.Segments = segments;
            d.Status = "downloading";
            d.Connections = 2;
        }
        RaiseChanged();
        using var group = CancellationTokenSource.CreateLinkedTokenSource(ct);
        // Paired tracks keep their probed transfer mode: track servers may require Range. The unranged 200/416
        // fallback is scoped to direct files, so a control response can never reach ffmpeg as media.
        await FirstFailureAsync([.. urls.Select(async (url, i) =>
        {
            try
            {
                var file = Path.Combine(dir, $"{i}.part");
                await File.WriteAllBytesAsync(file, [], group.Token);
                await TransferAsync(d, infos[i], segments[i], file, trackHeaders[i], group.Token, url, allowUnrangedFallback: false);
            }
            catch
            {
                await group.CancelAsync();
                throw;
            }
        })]);
        ct.ThrowIfCancellationRequested();
        lock (_gate) { d.Status = "assembling"; d.Speed = 0; }
        RaiseChanged();
        var combined = await Media.MuxTracksAsync(Tools.Ffmpeg, dir, 1, 2, ct);
        lock (_gate) d.Total = d.Downloaded = new FileInfo(combined).Length;
        await AssembleAsync(d, dir, ct, [combined], true);
    }

    // Waits for every worker, then rethrows the real failure: a sibling cancelled after it is never it (JS skips AbortError).
    private static async Task FirstFailureAsync(Task[] tasks)
    {
        await Task.WhenAll(tasks).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        if ((tasks.FirstOrDefault(t => t.IsFaulted && t.Exception!.InnerException is not OperationCanceledException) ??
             tasks.FirstOrDefault(t => !t.IsCompletedSuccessfully)) is { } failed)
            await failed;
    }
}
