using MonoTorrent;
using MonoTorrent.Client;

namespace Fetchly.Core;

/// <summary>
/// Downloads (and then seeds) one torrent through the shared BitTorrent engine.
/// The job keeps running while seeding; <see cref="PayloadCompleted"/> fires when the files are complete so the
/// manager can mark the link finished while the job continues to upload until the seeding goal is reached.
/// </summary>
public sealed class TorrentDownloadJob : DownloadJob
{
    private long _bytes;
    private int _peers;
    private volatile bool _seeding;
    private TorrentManager? _mgr;
    private long _selectedSize;

    /// <summary>The files were already complete in an earlier session; only seeding is needed.</summary>
    public bool SeedOnly { get; init; }

    /// <summary>Raised once when the selected files are complete.</summary>
    public event Action? PayloadCompleted;

    /// <summary>True while the job is only uploading (it then does not occupy a download slot).</summary>
    public bool IsSeeding => _seeding;

    public TorrentDownloadJob(JobContext ctx) : base(ctx) { }

    public override long BytesDone => Interlocked.Read(ref _bytes);
    public override int ActiveConnections => Volatile.Read(ref _peers);
    public override SegmentInfo[] GetSegments() => Array.Empty<SegmentInfo>();

    public override async Task<JobResult> RunAsync(CancellationToken ct)
    {
        try { return await RunInner(ct).ConfigureAwait(false); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return new JobResult(JobOutcome.Stopped); }
        catch (FatalJobException f) { return new JobResult(f.Offline ? JobOutcome.Offline : JobOutcome.Failed, f.Message); }
        catch (Exception ex)
        {
            bool retry = IsRetryable(ex);
            if (!retry) Log.Error($"[{Item.DisplayName}] torrent failed", ex);
            return new JobResult(JobOutcome.Failed, Describe(ex), retry);
        }
    }

    private static string Rate(long bps) => bps > 0 ? Fmt.Speed(bps) : "0 B/s";

    private async Task<JobResult> RunInner(CancellationToken ct)
    {
        var item = Item;
        var s = Ctx.Settings ?? throw new FatalJobException("Settings unavailable");
        var svc = Ctx.Torrent ?? throw new FatalJobException("The BitTorrent engine is not available");
        Directory.CreateDirectory(Ctx.Folder);
        item.Kind = DownloadKind.Torrent;
        item.Detail = "Preparing torrent…";

        // ---------------- 1. metadata source ----------------
        Torrent? torrent = null;
        MagnetLink? magnet = null;
        if (!string.IsNullOrEmpty(item.TorrentFilePath) && TorrentLinks.TryLoadFile(item.TorrentFilePath!, out var saved, out _)) torrent = saved;
        else if (TorrentLinks.TryParseMagnet(item.Url, out var m)) magnet = m;
        else if (Uri.TryCreate(item.Url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https")
        {
            var timeout = Ctx.ConnectTimeout + Ctx.ReadTimeout;
            var (t, bytes) = await TorrentLinks.FetchAsync(Ctx.Http.Web, uri, Ctx.Request, timeout, ct).ConfigureAwait(false);
            torrent = t;
            item.TorrentFilePath = TorrentLinks.SaveCopy(bytes, t);
        }
        else throw new FatalJobException("Not a magnet link or .torrent address");
        var hashes = torrent?.InfoHashes ?? magnet!.InfoHashes;
        item.InfoHash = TorrentLinks.HashKey(hashes);

        // ---------------- 2. engine / manager ----------------
        var engine = await svc.GetEngineAsync().ConfigureAwait(false);
        var mgr = engine.Torrents.FirstOrDefault(t => t.InfoHashes.Equals(hashes));
        if (mgr == null)
        {
            var ts = svc.MakeTorrentSettings();
            mgr = torrent != null ? await engine.AddAsync(torrent, Ctx.Folder, ts).ConfigureAwait(false)
                                  : await engine.AddAsync(magnet!, Ctx.Folder, ts).ConfigureAwait(false);
        }
        _mgr = mgr;
        long uploadBase = item.TorrentUploaded;
        long monitorBase = mgr.Monitor.DataBytesUploaded;
        long lastUploaded = uploadBase;
        var lastTick = DateTime.UtcNow;
        bool metadataApplied = false, payloadDone = false;
        double seedAcc = 0;
        try
        {
            if (mgr.HasMetadata)
            {
                metadataApplied = true;                      // file selection must be in place before the first piece is requested
                await OnMetadataAsync(s, mgr).ConfigureAwait(false);
            }
            await mgr.StartAsync().ConfigureAwait(false);
            await AddExtraPeersAsync(s, svc, mgr).ConfigureAwait(false);
            int ticks = 0;

            while (true)
            {
                await Task.Delay(metadataApplied ? 500 : 100, ct).ConfigureAwait(false);
                ticks++;
                var now = DateTime.UtcNow;
                double dt = (now - lastTick).TotalSeconds;
                lastTick = now;

                if (mgr.State == TorrentState.Error)
                    throw new FatalJobException("Torrent error: " + (mgr.Error?.Reason.ToString() ?? "unknown") + (mgr.Error?.Exception != null ? " – " + mgr.Error.Exception.Message : ""));

                Volatile.Write(ref _peers, mgr.OpenConnections);

                // peers that were handed to us manually: retry while we have nobody to talk to
                if (mgr.OpenConnections == 0 && ticks % 10 == 0) await AddExtraPeersAsync(s, svc, mgr).ConfigureAwait(false);

                if (!mgr.HasMetadata)
                {
                    item.Detail = $"Fetching metadata… ({mgr.OpenConnections} peers)";
                    continue;
                }
                if (!metadataApplied)
                {
                    metadataApplied = true;
                    await OnMetadataAsync(s, mgr).ConfigureAwait(false);
                }

                if (mgr.State is TorrentState.Hashing or TorrentState.HashingPaused or TorrentState.FetchingHashes or TorrentState.Starting)
                {
                    item.Detail = mgr.State == TorrentState.Hashing ? $"Checking files… {mgr.Progress:0}%" : "Starting…";
                    continue;
                }

                // ---- statistics ----
                var mon = mgr.Monitor;
                long uploaded = uploadBase + Math.Max(0, mon.DataBytesUploaded - monitorBase);
                item.TorrentUploaded = uploaded;
                long total = Math.Max(1, _selectedSize);
                bool complete = mgr.HashChecked && (mgr.Complete || mgr.State == TorrentState.Seeding || mgr.PartialProgress >= 99.999);
                long done = complete ? _selectedSize : (long)(_selectedSize * Math.Clamp(mgr.PartialProgress, 0, 100) / 100.0);
                Interlocked.Exchange(ref _bytes, done);
                item.UploadSpeed = mon.UploadRate;
                int seeds = mgr.Peers.Seeds, leechs = mgr.Peers.Leechs;
                double ratio = (double)uploaded / total;

                if (!complete)
                {
                    if (SeedOnly && mgr.HashChecked)
                        throw new FatalJobException("The downloaded files are missing or incomplete – reset the link to download again");
                    item.Detail = $"Downloading · {mgr.OpenConnections} peers";
                    item.TorrentInfo = $"Peers {mgr.OpenConnections} ({seeds} seeds, {leechs} leechers) · ↓ {Rate(mon.DownloadRate)} · ↑ {Rate(mon.UploadRate)} · uploaded {Fmt.Bytes(uploaded)} · ratio {ratio:0.00} · {item.InfoHash}";
                    continue;
                }

                // ---- complete: decide about seeding ----
                var goal = TorrentSeedPolicy.Resolve(s, item);
                if (!payloadDone)
                {
                    payloadDone = true;
                    bool seedNow = !item.SeedingComplete && !TorrentSeedPolicy.IsReached(goal, ratio, item.SeedSeconds);
                    if (!SeedOnly)
                    {
                        _seeding = seedNow;
                        PayloadCompleted?.Invoke();
                    }
                    else _seeding = seedNow;
                    if (!seedNow)
                    {
                        item.SeedingComplete = true;
                        return new JobResult(JobOutcome.Completed);
                    }
                }

                if (dt > 0 && dt < 10)
                {                                                       // (restarts/hibernation must not count as seeding time)
                    seedAcc += dt;
                    long whole = (long)seedAcc;
                    item.SeedSeconds += whole; seedAcc -= whole;
                }
                item.IsSeeding = true;
                item.Detail = $"seeding ↑ {Rate(mon.UploadRate)} · {ratio:0.00}";
                item.TorrentInfo = $"Seeding ({goal}) · peers {mgr.OpenConnections} ({leechs} leechers) · ↑ {Rate(mon.UploadRate)} · uploaded {Fmt.Bytes(uploaded)} · ratio {ratio:0.00} · seeded {FormatSeconds(item.SeedSeconds)} · {item.InfoHash}";
                if (TorrentSeedPolicy.IsReached(goal, ratio, item.SeedSeconds))
                {
                    item.SeedingComplete = true;
                    item.Detail = $"seeding finished (ratio {ratio:0.00}, {FormatSeconds(item.SeedSeconds)})";
                    return new JobResult(JobOutcome.Completed);
                }
                lastUploaded = uploaded;
            }
        }
        finally
        {
            _seeding = false;
            item.UploadSpeed = 0;
            item.IsSeeding = false;
            try { item.TorrentUploaded = Math.Max(item.TorrentUploaded, uploadBase + Math.Max(0, mgr.Monitor.DataBytesUploaded - monitorBase)); } catch { }
            _ = lastUploaded;
            try
            {
                await mgr.StopAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);       // also writes the fast-resume data
                await engine.RemoveAsync(mgr, RemoveMode.KeepAllData).ConfigureAwait(false);
            }
            catch (Exception ex) { Log.Warn("Stopping torrent failed: " + ex.Message); }
            _mgr = null;
        }
    }

    private static string FormatSeconds(long s) => s >= 3600 ? $"{s / 3600}h {s % 3600 / 60:00}m" : s >= 60 ? $"{s / 60}m {s % 60:00}s" : $"{s}s";

    private static async Task AddExtraPeersAsync(AppSettings s, TorrentService svc, TorrentManager mgr)
    {
        var peers = new List<Uri>();
        lock (svc.ExtraPeers) peers.AddRange(svc.ExtraPeers);
        foreach (var entry in s.TorrentExtraPeers.ToArray())
        {
            int colon = entry.LastIndexOf(':');
            if (colon <= 0 || !int.TryParse(entry[(colon + 1)..].Trim(), out var port) || port is < 1 or > 65535) continue;
            var host = entry[..colon].Trim();
            try
            {
                var ip = System.Net.IPAddress.TryParse(host, out var parsed) ? parsed
                    : (await System.Net.Dns.GetHostAddressesAsync(host).ConfigureAwait(false)).FirstOrDefault(a => a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork);
                if (ip != null) peers.Add(new Uri($"ipv4://{ip}:{port}"));
            }
            catch { /* unresolved host: skip */ }
        }
        foreach (var p in peers)
        {
            try { await mgr.AddPeerAsync(new PeerInfo(p)).ConfigureAwait(false); } catch { /* peer may already be known */ }
        }
    }

    private async Task OnMetadataAsync(AppSettings s, TorrentManager mgr)
    {
        var item = Item;
        var name = FileNameUtil.Sanitize(mgr.Torrent?.Name ?? mgr.Name, "torrent");
        item.FileName = name;
        item.TargetPath = Path.Combine(Ctx.Folder, name);
        item.ResumeSupported = true;
        item.InfoHash = TorrentLinks.HashKey(mgr.InfoHashes);

        // keep a copy of metadata obtained through a magnet link
        if (string.IsNullOrEmpty(item.TorrentFilePath) && !string.IsNullOrEmpty(mgr.MetadataPath) && File.Exists(mgr.MetadataPath))
        {
            try
            {
                var dest = Path.Combine(TorrentLinks.TorrentsDir, item.InfoHash + ".torrent");
                File.Copy(mgr.MetadataPath, dest, true);
                item.TorrentFilePath = dest;
            }
            catch { /* the engine's own cache still has it */ }
        }

        await ApplyFileSelectionAsync().ConfigureAwait(false);

        if (mgr.Torrent is { IsPrivate: false })
        {
            foreach (var t in s.TorrentExtraTrackers)
            {
                if (!Uri.TryCreate(t, UriKind.Absolute, out var tu)) continue;
                try { await mgr.TrackerManager.AddTrackerAsync(tu).ConfigureAwait(false); } catch { }
            }
        }
    }

    /// <summary>Applies <see cref="DownloadItem.TorrentSkippedFiles"/> to the running torrent.</summary>
    public async Task ApplyFileSelectionAsync()
    {
        var mgr = _mgr;
        if (mgr == null || !mgr.HasMetadata) return;
        var skip = Item.TorrentSkippedFiles.ToHashSet();
        long size = 0;
        for (int i = 0; i < mgr.Files.Count; i++)
        {
            var f = mgr.Files[i];
            bool skipped = skip.Contains(i);
            var want = skipped ? Priority.DoNotDownload : Priority.Normal;
            if (f.Priority != want) await mgr.SetFilePriorityAsync(f, want).ConfigureAwait(false);
            if (!skipped) size += f.Length;
        }
        if (size == 0) throw new FatalJobException("No files are selected for download");
        _selectedSize = size;
        Item.TotalSize = size;
    }
}
