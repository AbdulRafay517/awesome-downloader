using System.Diagnostics;
using System.Net;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using MonoTorrent;
using MonoTorrent.Client;
using MonoTorrent.Connections;
using MonoTorrent.Dht;
using MonoTorrent.PiecePicking;
using MonoTorrent.Trackers;

namespace AwesomeDownloader.Core.Backend;

internal sealed partial class TorrentEngine
{
    // Runs work as the torrent's only job, then lets Tick bring the torrent back to what its status asks. Unlike a job that Tick
    // starts, a failure goes to the caller and leaves the status alone.
    private async Task WorkAsync(Entry e, Func<Task> work)
    {
        Task? job = null;
        ExceptionDispatchInfo? failure = null;
        await BetweenJobsAsync(e, () =>
        {
            Begin(e, async _ =>
            {
                try { await work(); }
                catch (Exception ex) { failure = ExceptionDispatchInfo.Capture(ex); }
            });
            job = e.Job;
        });
        await job!;
        await CarryOutAsync(e);
        failure?.Throw();
    }

    // The next four are for use in a job.
    private Task StopIfRunningAsync(Entry e) => e.IsRunning ? StopTorrentAsync(e) : Task.CompletedTask;

    // Takes a stopped torrent out of MonoTorrent; its next start registers it afresh.
    private async Task UnregisterAsync(Entry e)
    {
        if (e.Manager is not { } manager) return;
        await Engine().RemoveAsync(manager, RemoveMode.KeepAllData);
        lock (_gate) e.Manager = null;
    }

    // Without this data the next start checks the files in full.
    private async Task DeleteFastResumeAsync(TorrentRecord r)
    {
        await _resumeLock.WaitAsync();
        try { DeleteIfExists(CachePath("fastresume", r, ".fresume")); }
        finally { _resumeLock.Release(); }
    }

    private byte[] ReadMetadata(TorrentRecord r)
    {
        var path = TorrentStore.MetadataPath(_dataDirectory, r.InfoHash);
        if (!File.Exists(path)) throw new InvalidOperationException("The saved copy of this torrent is missing. Remove it and add it again.");
        return File.ReadAllBytes(path);
    }

    // MonoTorrent's own files. The name goes through MetadataPath because that refuses a hash that is not one.
    private string CachePath(string folder, TorrentRecord r, string extension) =>
        Path.Combine(CacheDirectory, folder, Path.GetFileNameWithoutExtension(TorrentStore.MetadataPath(_dataDirectory, r.InfoHash)).ToUpperInvariant() + extension);

    private static void DeleteIfExists(string path)
    {
        // File.Delete accepts a missing file but not a missing folder.
        if (File.Exists(path)) File.Delete(path);
    }

    // Drops an inspection. False, and nothing happens, for a torrent that is confirmed or gone.
    private bool Discard(Entry e)
    {
        CancellationTokenSource? fetch;
        lock (_gate)
        {
            if (!e.Record.Pending || !_entries.Remove(e)) return false;
            (fetch, e.Fetch) = (e.Fetch, null);
        }
        // Not under _gate: this runs what waits for it.
        fetch?.Cancel();
        fetch?.Dispose();
        return true;
    }

    private async Task RemoveAsync(Entry e, bool deleteData)
    {
        if (Discard(e)) return;
        await WorkAsync(e, async () =>
        {
            var r = e.Record;
            List<(string Folder, string[] Files)> data = [];
            var hasFolders = Directory.Exists(r.Directory) && (r.MovingTo is null || Directory.Exists(r.MovingTo));
            // Its files are probably on an unplugged drive. Going on would leave them there for good, without a word.
            if (deleteData && !hasFolders && (r.Downloaded > 0 || r.MovingTo is not null))
                throw new InvalidOperationException("The save folder is not available. Connect the drive, or delete the torrent without its files.");
            if (deleteData && hasFolders)
            {
                if (!File.Exists(TorrentStore.MetadataPath(_dataDirectory, r.InfoHash)))
                    throw new InvalidOperationException("This torrent's file list is gone, so it can only be deleted without its files.");
                var metadata = ReadMetadata(r);
                foreach (var folder in new[] { r.Directory, r.MovingTo }.OfType<string>()) data.Add((folder, DataFiles(metadata, folder)));
            }
            await StopIfRunningAsync(e);
            await UnregisterAsync(e);
            lock (_gate) _entries.Remove(e);
            // First of all, so that a restart does not bring the torrent back and download again what is deleted next.
            await PersistAsync();
            await DeleteFastResumeAsync(r);
            DeleteIfExists(CachePath("metadata", r, ".torrent"));
            DeleteIfExists(TorrentStore.MetadataPath(_dataDirectory, r.InfoHash));
            string? error = null;
            foreach (var (folder, files) in data)
            {
                foreach (var file in files)
                {
                    try { DeleteIfExists(file); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { error ??= ex.Message; }
                }
                DeleteEmptyFolders(files, folder);
            }
            if (error is not null) throw new InvalidOperationException($"The torrent was removed, but some of its files could not be deleted: {error}");
        });
    }

    // Where the files of a torrent are when it is saved in directory, in the order of its file list.
    internal static string[] DataFiles(byte[] metadata, string directory)
    {
        var files = TorrentSource.Files(metadata);
        var root = files.Count > 1 ? TorrentSource.FolderOnDisk(directory, Torrent.Load(metadata).Name) : directory;
        var paths = files.Select(f => TorrentSource.FileOnDisk(root, f.Path)).ToArray();
        // Files refuses such paths already. This decides what gets deleted, so look once more.
        if (paths.Any(p => Path.GetRelativePath(directory, p) is var relative && (Path.IsPathRooted(relative) || relative.Split(Path.DirectorySeparatorChar)[0] == "..")))
            throw new InvalidOperationException("This torrent contains unsafe file paths.");
        return paths;
    }

    // Deletes the folders that held files, up to but not including directory. One that still holds something stays.
    private static void DeleteEmptyFolders(string[] files, string directory)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        foreach (var file in files)
        {
            try { for (var folder = Path.GetDirectoryName(file)!; folder.Length > root.Length; folder = Path.GetDirectoryName(folder)!) Directory.Delete(folder); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    private Task RecheckAsync(Entry e) => WorkAsync(e, async () =>
    {
        await StopIfRunningAsync(e);
        // Registered afresh and without fast-resume data, a torrent is checked in full, also when the check is interrupted.
        await UnregisterAsync(e);
        await DeleteFastResumeAsync(e.Record);
        lock (_gate)
        {
            if (e.Record.Status == "scheduled") return;
            SetStatus(e, "queued");
            e.Record.Error = null;
        }
    });

    private async Task MoveAsync(Entry e, string? directory)
    {
        if (directory is null || !Path.IsPathFullyQualified(directory)) throw new InvalidOperationException("Choose an absolute folder.");
        var target = Path.GetFullPath(directory);
        var hasMoved = false;
        try
        {
            await WorkAsync(e, async () =>
            {
                var r = e.Record;
                if (r.MovingTo is not null) await FinishMoveAsync(e);
                if (string.Equals(Path.TrimEndingDirectorySeparator(target), Path.TrimEndingDirectorySeparator(r.Directory), StringComparison.OrdinalIgnoreCase)) return;
                var metadata = ReadMetadata(r);
                var from = DataFiles(metadata, r.Directory);
                var to = DataFiles(metadata, target);
                if (from.Zip(to).FirstOrDefault(p => File.Exists(p.First) && File.Exists(p.Second)).Second is { } taken) throw new InvalidOperationException($"There is already a file at {taken}.");
                var isElsewhere = !from.Any(File.Exists);
                // The user may have moved the files already, and shows where to. If they are nowhere, their drive is probably unplugged.
                if (isElsewhere && r.Downloaded > 0 && !Directory.Exists(r.Directory) && !to.Any(File.Exists)) throw new InvalidOperationException($"The save folder is missing: {r.Directory}");
                try { Directory.CreateDirectory(target); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { throw new InvalidOperationException($"This folder cannot be used: {ex.Message}", ex); }

                await StopIfRunningAsync(e);
                await UnregisterAsync(e);
                if (isElsewhere) await DeleteFastResumeAsync(r);
                lock (_gate) r.MovingTo = target;
                await PersistAsync();
                try
                {
                    await FinishMoveAsync(e);
                    hasMoved = true;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    lock (_gate) Fail(e, $"The files could not be moved: {ex.Message}");
                    var original = r.Directory;
                    // Back to where they were. If that fails too, the next start of the torrent or the app tries again. The record
                    // is turned around only after the first step, because only a move to the new folder looks for such files there.
                    try
                    {
                        BringBackPartialFiles(from, to);
                        lock (_gate) (r.Directory, r.MovingTo) = (target, original);
                        await FinishMoveAsync(e, isUndo: true);
                    }
                    catch (Exception undo) when (undo is IOException or UnauthorizedAccessException)
                    {
                        var message = $"The files could not be moved, and some could not be put back. They are in {original} and {target}. {undo.Message}";
                        lock (_gate) Fail(e, message);
                        throw new InvalidOperationException(message, undo);
                    }
                }
            });
        }
        // The files are in their new folder, and only the save after that failed. The next tick saves again.
        catch (Exception ex) when (hasMoved)
        {
            Trace.TraceError($"Torrents were not saved: {ex}");
            RaiseChanged();
        }
    }

    // A file that a failed move left in the new folder under its temporary name.
    private static void BringBackPartialFiles(string[] from, string[] to)
    {
        foreach (var (original, final) in from.Zip(to))
        {
            var partial = final + ".moving";
            // A torrent can have a file with such a name of its own.
            if (!File.Exists(partial) || to.Contains(partial)) continue;
            // An original that is still there means the copy to the other drive did not get to its end.
            if (File.Exists(original)) File.Delete(partial);
            else
            {
                File.Move(partial, original + ".moving", overwrite: true);
                File.Move(original + ".moving", original);
            }
        }
    }

    // Moves what is still in Directory to MovingTo. A file has its real name in the new place only once it is there in full, so
    // this can carry on after the app was killed in the middle. MonoTorrent's own move could not, and it does not report failures.
    private async Task FinishMoveAsync(Entry e, bool isUndo = false)
    {
        var r = e.Record;
        var target = r.MovingTo!;
        var metadata = ReadMetadata(r);
        var from = DataFiles(metadata, r.Directory);
        var to = DataFiles(metadata, target);
        foreach (var (source, final) in from.Zip(to))
        {
            if (MovingFile is { } moving) await moving(source);
            // The rest follows at the next start. Until then neither folder has all files, so the caller must not carry on.
            if (_closing) throw new OperationCanceledException("The app is closing. The move will finish at the next start.");
            // This one never left, so whatever has its name in the other folder is not ours.
            if (isUndo && File.Exists(final)) continue;
            // A move that was cut short does not know which way it was going, so it never takes a file that is in its way.
            if (File.Exists(source) && File.Exists(final)) throw new IOException($"There is already a file at {final}.");
            var partial = final + ".moving";
            if (File.Exists(source))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(final)!);
                File.Move(source, partial, overwrite: true);
            }
            if (File.Exists(partial)) File.Move(partial, final);
        }
        DeleteEmptyFolders(from, r.Directory);
        lock (_gate)
        {
            r.Directory = target;
            r.MovingTo = null;
        }
        // The move is done, saved or not. PersistAsync leaves _unsaved set, so the next tick saves it.
        try { await PersistAsync(); }
        catch (Exception ex) { Trace.TraceError($"Torrents were not saved: {ex}"); }
    }

    // MonoTorrent only accepts another picker while the torrent is stopped.
    private Task SetSequentialAsync(Entry e, bool enabled) => e.Record.Sequential == enabled ? Task.CompletedTask : WorkAsync(e, async () =>
    {
        await StopIfRunningAsync(e);
        if (e.Manager is { } manager) await manager.ChangePickerAsync(Picker(enabled));
        lock (_gate) e.Record.Sequential = enabled;
    });

    private static StandardPieceRequester Picker(bool sequential) =>
        new(new PieceRequesterSettings(allowPrioritisation: true, allowRandomised: !sequential, allowRarestFirst: !sequential));

    private Task SetPrioritiesAsync(Entry e, List<string> priorities) => WorkAsync(e, async () =>
    {
        var held = BytesHeld(e.Record, e.Manager, e.Files);
        if (e.Manager is { } manager) await ApplyPrioritiesAsync(manager, priorities);
        lock (_gate)
        {
            var r = e.Record;
            r.Priorities = priorities;
            r.Size = e.Files.Where(f => !IsSkipped(priorities, f.Index)).Sum(f => f.Size);
            r.Downloaded = e.Files.Where(f => !IsSkipped(priorities, f.Index)).Sum(f => held[f.Index]);
            if (!HasAll(r)) r.CompletedAt = null;
            if (r.Status is not ("completed" or "paused")) return;
            r.Status = HasAll(r) ? "completed" : "paused";
            if (HasAll(r)) r.CompletedAt ??= Iso(DateTimeOffset.UtcNow);
        }
    });

    private static async Task ApplyPrioritiesAsync(TorrentManager manager, List<string> priorities)
    {
        for (var i = 0; i < manager.Files.Count && i < priorities.Count; i++)
            await manager.SetFilePriorityAsync(manager.Files[i], priorities[i] switch { "skip" => Priority.DoNotDownload, "high" => Priority.High, _ => Priority.Normal });
    }

    // Per file. For a torrent that has not run since the app started, only its fast-resume data can tell.
    private long[] BytesHeld(TorrentRecord r, TorrentManager? manager, IReadOnlyList<TorrentFileInfo> files)
    {
        if (manager is not null) return [.. manager.Files.Select(f => f.BytesDownloaded())];
        if (!FastResume.TryLoad(CachePath("fastresume", r, ".fresume"), out var data)) return [.. files.Select(f => HasAll(r) && !IsSkipped(r.Priorities, f.Index) ? f.Size : 0)];
        return [.. Torrent.Load(ReadMetadata(r)).Files.Select(f =>
        {
            var pieces = Enumerable.Range(f.StartPieceIndex, f.EndPieceIndex - f.StartPieceIndex + 1).ToList();
            return f.Length * pieces.Count(i => i < data.Bitfield.Length && data.Bitfield[i]) / pieces.Count;
        })];
    }

    private async Task ChangeTrackersAsync(Entry e, string? remove, string? add)
    {
        var added = add is null ? null : TrackerUri(add.Trim()) ?? throw new InvalidOperationException("Invalid tracker address.");
        await WorkAsync(e, async () =>
        {
            var r = e.Record;
            var torrent = Torrent.Load(ReadMetadata(r));
            if (torrent.IsPrivate) throw new InvalidOperationException("Trackers of a private torrent cannot be changed.");
            if (remove is not null && !TrackerUrls(torrent, r).Contains(remove)) throw new InvalidOperationException("Tracker not found.");
            if (e.Manager is { } manager)
            {
                if (remove is not null) await RemoveTrackerAsync(manager, remove);
                if (added is not null) await AddTrackerAsync(manager, added);
            }
            lock (_gate)
            {
                if (remove is not null)
                {
                    r.AddedTrackers.Remove(remove);
                    r.RemovedTrackers.Add(remove);
                }
                if (added is not null)
                {
                    r.RemovedTrackers.Remove(added.OriginalString);
                    if (!TrackerUrls(torrent, r).Contains(added.OriginalString)) r.AddedTrackers.Add(added.OriginalString);
                }
            }
        });
    }

    private static Uri? TrackerUri(string address) =>
        Uri.TryCreate(address, UriKind.Absolute, out var uri) && uri is { Scheme: "http" or "https" or "udp", Host.Length: > 0 } ? uri : null;

    // The trackers MonoTorrent has for a torrent once it is registered.
    private static List<string> TrackerUrls(Torrent torrent, TorrentRecord r) =>
        [.. torrent.AnnounceUrls.SelectMany(group => group).Where(url => TrackerUri(url) is not null).Except(r.RemovedTrackers).Union(r.AddedTrackers)];

    private static async Task AddTrackerAsync(TorrentManager manager, Uri uri)
    {
        if (!manager.TrackerManager.Tiers.Any(tier => tier.Trackers.Any(t => t.Uri.OriginalString == uri.OriginalString))) await manager.TrackerManager.AddTrackerAsync(uri);
    }

    private static async Task RemoveTrackerAsync(TorrentManager manager, string url)
    {
        foreach (var tier in manager.TrackerManager.Tiers.Where(tier => tier.Trackers.Any(t => t.Uri.OriginalString == url)).ToList())
        {
            foreach (var tracker in tier.Trackers) await manager.TrackerManager.RemoveTrackerAsync(tracker);
            // A group that loses the tracker it was using can point past its end, which stops all announces. So each of the others
            // gets a group of its own, which also makes MonoTorrent turn to them at once.
            foreach (var tracker in tier.Trackers.Where(t => t.Uri.OriginalString != url)) await manager.TrackerManager.AddTrackerAsync(tracker);
        }
    }

    public async Task<TorrentDetails> DetailsAsync(string id)
    {
        TorrentRecord r;
        IReadOnlyList<TorrentFileInfo> files;
        TorrentManager? manager;
        bool isRunning;
        int dhtPeers, exchangedPeers;
        lock (_gate)
        {
            var e = _entries.Find(x => !x.Record.Pending && x.Record.Id == id) ?? throw new InvalidOperationException("Torrent not found.");
            (r, files, manager, isRunning, dhtPeers, exchangedPeers) = (Clone(e.Record), e.Files, e.Manager, e.IsRunning, e.DhtPeers, e.ExchangedPeers);
        }
        // ponytail: a torrent that has not run yet is read from disk on every call; keep it in Entry if polling a huge one is slow.
        var torrent = manager?.Torrent ?? Torrent.Load(ReadMetadata(r));
        var held = BytesHeld(r, manager, files);
        List<TorrentTrackerInfo> trackers = manager is null
            ? [.. TrackerUrls(torrent, r).Select(url => new TorrentTrackerInfo(url, "Stopped", 0, 0, null, !torrent.IsPrivate))]
            : await OnLoopAsync(() => manager.TrackerManager.Tiers.SelectMany(tier => tier.Trackers.Select(t => TrackerInfo(tier, t, isRunning, !torrent.IsPrivate))).ToList());
        if (isRunning && manager!.CanUseDht && manager.Engine!.Settings.DhtEndPoint is not null)
            trackers.Add(new("DHT", manager.Engine.Dht.State == DhtState.Ready ? "Working" : "Connecting…", 0, dhtPeers, null, false));
        if (isRunning && manager!.Settings.AllowPeerExchange && !torrent.IsPrivate)
            trackers.Add(new("Peer exchange", "Working", 0, exchangedPeers, null, false));
        var peers = isRunning ? await manager!.GetPeersAsync() : [];
        return new(r.InfoHash, files.Sum(f => f.Size), r.ActiveSeconds, torrent.IsPrivate,
            [.. files.Select(f => f with { Downloaded = held[f.Index], Priority = r.Priorities.ElementAtOrDefault(f.Index) ?? "normal" })],
            [.. peers.Select(p => new TorrentPeerInfo(p.Uri.Authority, p.ClientApp.Client == ClientApp.Unknown ? p.ClientApp.ShortId : p.ClientApp.Client.ToString(),
                p.BitField.PercentComplete, p.Monitor.DownloadRate, p.Monitor.UploadRate, p.EncryptionType != EncryptionType.PlainText))],
            trackers);
    }

    private static TorrentTrackerInfo TrackerInfo(TrackerTier tier, ITracker tracker, bool isRunning, bool editable)
    {
        // Only the tracker in use of a group has been asked for its counts.
        var counts = tier.ActiveTracker == tracker ? tier.ScrapeInfo.Values.FirstOrDefault() : default;
        var status = !isRunning ? "Stopped" : tracker.Status switch
        {
            TrackerState.Unknown => "Not contacted yet",
            TrackerState.Connecting => "Connecting…",
            TrackerState.Ok => "Working",
            _ => tracker.FailureMessage is { Length: > 0 } reason ? reason : "Not working"
        };
        var wait = (tracker.Status == TrackerState.Ok ? tracker.UpdateInterval : tracker.MinUpdateInterval) - tracker.TimeSinceLastAnnounce;
        DateTimeOffset? next = isRunning && tracker.TimeSinceLastAnnounce != TimeSpan.MaxValue ? DateTimeOffset.UtcNow + wait : null;
        return new(tracker.Uri.OriginalString, status, counts.Complete, counts.Incomplete, next, editable);
    }

    public async Task<TorrentOptions> UpdateOptionsAsync(JsonElement patch)
    {
        TorrentOptions previous, next;
        await _settingsLock.WaitAsync();
        try
        {
            ObjectDisposedException.ThrowIf(_closing, this);
            previous = Options;
            next = TorrentOptions.Validate(previous, patch);
            var bans = next.BlocklistPath == previous.BlocklistPath ? _bans : ReadBlocklist(next.BlocklistPath);
            lock (_gate) Options = next;
            try { await PersistAsync(); }
            catch { lock (_gate) Options = previous; throw; }
            _bans = bans;
        }
        finally { _settingsLock.Release(); }

        // Otherwise the next start applies them.
        if (_engine is { IsRunning: true })
        {
            await ApplyOptionsAsync();
            // MonoTorrent holds only new connections to these two, so the present ones have to go.
            if (next.Encryption != previous.Encryption || next.BlocklistPath != previous.BlocklistPath) await ReconnectAllAsync();
        }
        Tick();
        RaiseChanged();
        return next;
    }

    private async Task ReconnectAllAsync()
    {
        List<Entry> connected;
        lock (_gate) connected = [.. _entries.Where(e => e.Manager is { State: TorrentState.Downloading or TorrentState.Seeding })];
        await Task.WhenAll(connected.Select(async e =>
        {
            try { await WorkAsync(e, () => StopIfRunningAsync(e)); }
            // It was removed meanwhile, or the app is closing.
            catch (InvalidOperationException ex) { Trace.TraceWarning($"{e.Record.Name} did not reconnect: {ex.Message}"); }
        }));
    }

    // Creates the MonoTorrent engine if need be, and brings its settings in line with Options.
    private async Task<ClientEngine> ApplyOptionsAsync()
    {
        await _settingsLock.WaitAsync();
        try
        {
            var engine = Engine();
            var (options, applied) = (Options, _applied!);
            if (_closing) return engine;
            if (options != applied)
            {
                var settings = new EngineSettingsBuilder(engine.Settings);
                Configure(settings, options);
                // Left alone unless they changed: setting them again closes the port, and it may not be the one in the options.
                if (options.Port != applied.Port) settings.ListenEndPoints = new() { ["ipv4"] = new(_listenAddress, options.Port) };
                if (options.Port != applied.Port || options.Dht != applied.Dht)
                    settings.DhtEndPoint = options.Dht ? new(_listenAddress, settings.ListenEndPoints["ipv4"].Port) : null;
                await engine.UpdateSettingsAsync(settings.ToSettings());
                List<TorrentManager> managers;
                lock (_gate) managers = [.. _entries.Select(e => e.Manager).OfType<TorrentManager>()];
                foreach (var manager in managers) await manager.UpdateSettingsAsync(ManagerSettings(options, manager.Torrent!.IsPrivate));
                _applied = options;
            }
            // MonoTorrent says nothing when its port is taken; it just stops accepting connections.
            if (_listener?.Status == ListenerStatus.PortNotFree)
                await engine.UpdateSettingsAsync(new EngineSettingsBuilder(engine.Settings)
                {
                    ListenEndPoints = new() { ["ipv4"] = new(_listenAddress, 0) },
                    DhtEndPoint = engine.Settings.DhtEndPoint is null ? null : new(_listenAddress, 0)
                }.ToSettings());
            return engine;
        }
        finally { _settingsLock.Release(); }
    }

    private static void Configure(EngineSettingsBuilder settings, TorrentOptions options)
    {
        settings.AllowLocalPeerDiscovery = options.LocalDiscovery;
        settings.AllowPortForwarding = options.PortForwarding;
        settings.AllowedEncryption = options.Encryption switch
        {
            "require" => [EncryptionType.RC4Full, EncryptionType.RC4Header],
            "disable" => [EncryptionType.PlainText],
            _ => [EncryptionType.RC4Full, EncryptionType.RC4Header, EncryptionType.PlainText]
        };
        settings.MaximumDownloadRate = options.DownloadLimitKbps * 1024;
        settings.MaximumUploadRate = options.UploadLimitKbps * 1024;
    }

    private static BanList ReadBlocklist(string path)
    {
        var bans = new BanList();
        if (path.Length == 0) return bans;
        try { bans.AddRange(Blocklist.Parse(File.ReadLines(path)).SelectMany(SplitAtSignBit)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw new InvalidOperationException($"The IP blocklist could not be read: {e.Message}", e); }
        return bans;
    }

    // MonoTorrent compares addresses as signed numbers, so a range across 128.0.0.0 would hold nothing.
    private static IEnumerable<AddressRange> SplitAtSignBit((IPAddress Start, IPAddress End) range)
    {
        if (range.Start.GetAddressBytes()[0] >= 128 || range.End.GetAddressBytes()[0] < 128) return [new(range.Start, range.End)];
        return [new(range.Start, IPAddress.Parse("127.255.255.255")), new(IPAddress.Parse("128.0.0.0"), range.End)];
    }
}
