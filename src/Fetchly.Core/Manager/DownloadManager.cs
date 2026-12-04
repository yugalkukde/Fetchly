using System.Text.Json;

namespace Fetchly.Core;

/// <summary>Persistent log of finished downloads.</summary>
public sealed class HistoryStore
{
    private readonly string _path;
    private readonly object _gate = new();
    private bool _dirty;
    public BulkObservableCollection<HistoryEntry> Entries { get; } = new();
    private readonly List<HistoryEntry> _all = new();
    private const int Max = 5000;

    public HistoryStore(string? path = null)
    {
        _path = path ?? AppPaths.File("history.json");
        try
        {
            var text = AtomicFile.ReadAllTextWithBackup(_path);
            if (!string.IsNullOrWhiteSpace(text))
                _all.AddRange(JsonSerializer.Deserialize<List<HistoryEntry>>(text) ?? new());
        }
        catch (Exception ex) { Log.Error("Could not read history", ex); }
        Entries.ReplaceAll(_all.OrderByDescending(e => e.FinishedAt));
    }

    public void Add(HistoryEntry e)
    {
        lock (_gate)
        {
            _all.Add(e);
            if (_all.Count > Max) _all.RemoveRange(0, _all.Count - Max);
            _dirty = true;
        }
        UiContext.BeginInvoke(() => Entries.Insert(0, e));
    }

    public void Clear()
    {
        lock (_gate) { _all.Clear(); _dirty = true; }
        UiContext.BeginInvoke(() => Entries.ReplaceAll(Array.Empty<HistoryEntry>()));
    }

    public void Remove(IEnumerable<HistoryEntry> entries)
    {
        var set = entries.ToHashSet();
        lock (_gate) { _all.RemoveAll(set.Contains); _dirty = true; }
        UiContext.BeginInvoke(() => { foreach (var e in set) Entries.Remove(e); });
    }

    public void SaveIfDirty()
    {
        string json;
        lock (_gate)
        {
            if (!_dirty) return;
            json = JsonSerializer.Serialize(_all);
            _dirty = false;
        }
        try { AtomicFile.WriteAllText(_path, json); }
        catch (Exception ex) { Log.Error("Could not save history", ex); lock (_gate) _dirty = true; }
    }
}

/// <summary>
/// Owns the download list and the queue scheduler: starts/stops transfers, enforces connection and
/// speed limits, retries failures, applies time schedules, verifies hashes, extracts archives and persists state.
/// </summary>
public sealed class DownloadManager : ObservableObject, IDisposable
{
    private sealed class Running
    {
        public required DownloadJob Job;
        public required CancellationTokenSource Cts;
        public Task Task = Task.CompletedTask;
        public bool Force;
        public long LastBytes;
        public long LastTicks;
        public double SpeedEma;
        public DateTime Started = DateTime.UtcNow;
        public bool StoppedBySchedule;
        public bool Removing;
        public bool EarlyFinished;        // torrent: payload complete, job keeps seeding
        public bool SeedOnly;
        public Task? FinishTask;
        public long Counted;              // bytes of this job already added to the session / lifetime totals
    }

    private bool _lifetimeDirty;

    /// <summary>Adds the bytes a job transferred since the last call to the session and lifetime counters (live, not only on completion).</summary>
    private void CountBytes(Running r, long bytesDone)
    {
        long delta = bytesDone - r.Counted;
        if (delta == 0) return;
        if (delta < 0) { r.Counted = bytesDone; return; }      // the job restarted from zero: count the re-download again
        r.Counted = bytesDone;
        lock (_runLock) SessionBytes += delta;
        _s.LifetimeBytes += delta;
        _lifetimeDirty = true;
    }

    private static bool IsSeedingRun(Running r) => r.Job is TorrentDownloadJob { IsSeeding: true };

    private readonly AppSettings _s;
    private readonly HttpClientProvider _http;
    private readonly AccountManager _accounts;
    private readonly string _listPath;
    private readonly object _runLock = new();
    private readonly Dictionary<Guid, Running> _running = new();
    private readonly object _pumpLock = new();
    private readonly CancellationTokenSource _lifetime = new();
    private Task? _loop;
    private volatile bool _dirty;
    private long _lastSaveTicks;
    private int _finishedThisRun;
    private bool _isRunning;
    private int _tickCounter;
    private bool _disposed;

    public PackageList List { get; } = new();
    public RateLimiter GlobalLimiter { get; } = new();
    public HistoryStore History { get; }
    public TorrentService Torrents { get; }

    public event Action<DownloadItem>? ItemFinished;
    public event Action<DownloadItem>? ItemFailed;
    public event Action<DownloadPackage>? PackageFinished;
    public event Action? QueueFinished;
    public event Action<string, DownloadPackage>? PackageProcessed;

    public DownloadManager(AppSettings settings, HttpClientProvider http, AccountManager accounts, string? listPath = null, HistoryStore? history = null)
    {
        _s = settings; _http = http; _accounts = accounts;
        _listPath = listPath ?? AppPaths.File("downloads.json");
        History = history ?? new HistoryStore();
        List.StructureChanged += () => _dirty = true;
        Torrents = new TorrentService(settings, () => GlobalLimiter.BytesPerSecond);
    }

    // ------------------------------------------------------------ observable state

    public bool IsRunning { get => _isRunning; private set => Set(ref _isRunning, value); }

    private long _totalSpeed; private int _activeCount; private long _sessionBytes;
    private long _remaining; private TimeSpan? _queueEta; private bool _scheduleBlocked; private long _effectiveLimit;
    public long TotalSpeed { get => _totalSpeed; private set => Set(ref _totalSpeed, value); }
    private long _totalUpload;
    public long TotalUploadSpeed { get => _totalUpload; private set => Set(ref _totalUpload, value); }
    public int ActiveCount { get => _activeCount; private set => Set(ref _activeCount, value); }
    public long SessionBytes { get => _sessionBytes; private set => Set(ref _sessionBytes, value); }
    public long RemainingBytes { get => _remaining; private set => Set(ref _remaining, value); }
    public TimeSpan? QueueEta { get => _queueEta; private set => Set(ref _queueEta, value); }
    public bool ScheduleBlocked { get => _scheduleBlocked; private set => Set(ref _scheduleBlocked, value); }
    public long EffectiveSpeedLimit { get => _effectiveLimit; private set => Set(ref _effectiveLimit, value); }

    // ------------------------------------------------------------ lifecycle

    public void Load()
    {
        try
        {
            var text = AtomicFile.ReadAllTextWithBackup(_listPath);
            if (!string.IsNullOrWhiteSpace(text)) List.Load(text, resetTransientStates: true);
        }
        catch (Exception ex) { Log.Error("Could not read download list", ex); }
        _dirty = false;
    }

    public void StartScheduler()
    {
        if (_loop != null) return;
        _loop = Task.Run(() => LoopAsync(_lifetime.Token));
        if (_s.TorrentResumeSeeding) ResumeSeeding();
    }

    /// <summary>Continues seeding finished torrents whose seeding goal has not been reached yet.</summary>
    public void ResumeSeeding()
    {
        foreach (var i in List.SnapshotItems())
            if (CanSeed(i)) StartJob(i, seedOnly: true);
    }

    private bool CanSeed(DownloadItem i)
        => i.Kind == DownloadKind.Torrent && i.State == DownloadState.Finished && i.Enabled && !i.SeedingComplete
           && !IsItemRunning(i) && !TorrentSeedPolicy.IsReached(TorrentSeedPolicy.Resolve(_s, i), i.TorrentUploaded / (double)Math.Max(1, i.TotalSize), i.SeedSeconds);

    /// <summary>Start (or restart) seeding for finished torrents, ignoring a reached goal until it is evaluated again.</summary>
    public void StartSeeding(IEnumerable<DownloadItem> items)
    {
        foreach (var i in items)
        {
            if (i.Kind != DownloadKind.Torrent || i.State != DownloadState.Finished || IsItemRunning(i)) continue;
            i.SeedingComplete = false;
            StartJob(i, seedOnly: true);
        }
        _dirty = true;
    }

    /// <summary>Stop seeding; it is not resumed automatically afterwards.</summary>
    public void StopSeeding(IEnumerable<DownloadItem> items)
    {
        foreach (var i in items)
        {
            if (i.Kind != DownloadKind.Torrent) continue;
            i.SeedingComplete = true;
            Running? r;
            lock (_runLock) _running.TryGetValue(i.Id, out r);
            if (r != null && (r.EarlyFinished || r.SeedOnly)) r.Cts.Cancel();
        }
        _dirty = true;
    }

    /// <summary>Re-applies the user's file selection to a running torrent.</summary>
    public async Task ApplyTorrentFilesAsync(DownloadItem item)
    {
        Running? r;
        lock (_runLock) _running.TryGetValue(item.Id, out r);
        if (r?.Job is TorrentDownloadJob tj) await tj.ApplyFileSelectionAsync().ConfigureAwait(false);
        _dirty = true;
    }

    private async Task LoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(250));
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                try { Tick(); }
                catch (Exception ex) { Log.Error("Scheduler tick failed", ex); }
            }
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>Starts the queue (like JDownloader's "Start Downloads").</summary>
    public void Start()
    {
        _finishedThisRun = 0;
        foreach (var i in List.SnapshotItems())
            if (i.State == DownloadState.Stopped && i.Enabled) i.State = DownloadState.Queued;
        IsRunning = true;
        ResumeSeeding();
        Wake();
    }

    /// <summary>Stops the queue and all running transfers (progress is kept for resume).</summary>
    public void Stop()
    {
        lock (_pumpLock) IsRunning = false;       // an in-flight Pump finishes first, so nothing starts after this returns
        List<Running> rs;
        lock (_runLock) rs = _running.Values.ToList();
        foreach (var r in rs) r.Cts.Cancel();
    }

    public void Wake() { Task.Run(() => { try { Pump(); } catch (Exception ex) { Log.Error("Pump failed", ex); } }); }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
        List<Task> tasks;
        lock (_runLock) tasks = _running.Values.Select(r => r.Task).ToList();
        try { Task.WaitAll(tasks.ToArray(), TimeSpan.FromSeconds(8)); } catch { }
        _lifetime.Cancel();
        try { _loop?.Wait(1000); } catch { }
        try { Torrents.Dispose(); } catch { }
        SaveNow();
    }

    public void SaveNow()
    {
        try
        {
            _dirty = false;                       // clear first: changes made while serialising keep the flag set
            AtomicFile.WriteAllText(_listPath, List.Serialize());
        }
        catch (Exception ex) { _dirty = true; Log.Error("Could not save download list", ex); }
        try { History.SaveIfDirty(); } catch { }
    }

    // ------------------------------------------------------------ queries

    public bool ContainsUrl(string url)
    {
        foreach (var i in List.SnapshotItems())
            if (string.Equals(i.Url, url, StringComparison.Ordinal)) return true;
        return false;
    }

    public bool IsItemRunning(DownloadItem i) { lock (_runLock) return _running.ContainsKey(i.Id); }

    /// <summary>Jobs that occupy a download slot (seeding torrents do not).</summary>
    public int RunningCount { get { lock (_runLock) return _running.Values.Count(r => !IsSeedingRun(r)); } }
    public int SeedingCount { get { lock (_runLock) return _running.Values.Count(IsSeedingRun); } }

    // ------------------------------------------------------------ schedule helpers

    public bool ScheduleAllowsDownloads(DateTime now)
    {
        var windows = _s.Schedules.Where(r => r.Enabled && r.Kind == ScheduleKind.DownloadWindow).ToList();
        if (windows.Count == 0) return true;
        return windows.Any(w => w.IsActive(now));
    }

    public long ComputeSpeedLimit(DateTime now)
    {
        long limit = _s.ConfiguredSpeedLimitBytes;
        foreach (var r in _s.Schedules)
        {
            if (r.Kind != ScheduleKind.SpeedLimitWindow || !r.IsActive(now)) continue;
            long l = Math.Max(1, r.SpeedLimitKB) * 1024;
            limit = limit == 0 ? l : Math.Min(limit, l);
        }
        return limit;
    }

    // ------------------------------------------------------------ commands

    /// <summary>Queue the items and run them even when the queue is stopped or limits are reached.</summary>
    public void ForceStart(IEnumerable<DownloadItem> items)
    {
        foreach (var i in items)
        {
            if (i.State is DownloadState.Finished) continue;
            PrepareForStart(i);
            i.Enabled = true;
            i.ForceStart = true;
        }
        Wake();
    }

    /// <summary>Queue the items (and start the queue if needed).</summary>
    public void StartItems(IEnumerable<DownloadItem> items)
    {
        bool any = false;
        foreach (var i in items)
        {
            if (i.State is DownloadState.Finished) continue;
            PrepareForStart(i);
            i.Enabled = true;
            any = true;
        }
        if (any && !IsRunning) { IsRunning = true; _finishedThisRun = 0; }
        Wake();
    }

    private void PrepareForStart(DownloadItem i)
    {
        if (IsItemRunning(i)) return;
        if (i.State is DownloadState.Stopped or DownloadState.Failed or DownloadState.Offline or DownloadState.Skipped or DownloadState.Waiting)
        {
            i.State = DownloadState.Queued;
            i.Error = null;
            i.RetryAt = null;
            i.RetryCount = 0;
        }
        _dirty = true;
    }

    public void StopItems(IEnumerable<DownloadItem> items)
    {
        foreach (var i in items)
        {
            i.ForceStart = false;
            Running? r;
            lock (_runLock) _running.TryGetValue(i.Id, out r);
            if (r != null) r.Cts.Cancel();
            else if (i.State is DownloadState.Queued or DownloadState.Waiting) { i.State = DownloadState.Stopped; i.RetryAt = null; }
        }
        _dirty = true;
        CheckQueueFinished();
    }

    public void SetEnabled(IEnumerable<DownloadItem> items, bool enabled)
    {
        foreach (var i in items)
        {
            i.Enabled = enabled;
            if (!enabled) StopItems(new[] { i });
            else if (i.State == DownloadState.Stopped) i.State = DownloadState.Queued;
            i.RefreshStatusText();
        }
        _dirty = true;
        Wake();
    }

    private async Task StopAndWait(IEnumerable<DownloadItem> items)
    {
        var tasks = new List<Task>();
        foreach (var i in items)
        {
            lock (_runLock) { if (_running.TryGetValue(i.Id, out var r)) { r.Removing = true; r.Cts.Cancel(); tasks.Add(r.Task); } }
        }
        if (tasks.Count > 0) await Task.WhenAny(Task.WhenAll(tasks), Task.Delay(8000)).ConfigureAwait(false);
    }

    /// <summary>Forget progress and downloaded data; the item is queued again.</summary>
    public async Task ResetItemsAsync(IEnumerable<DownloadItem> items, bool deleteFinishedFile = true)
    {
        var list = items.ToList();
        await StopAndWait(list).ConfigureAwait(false);
        foreach (var i in list)
        {
            DeletePartial(i);
            if (i.Kind == DownloadKind.Torrent) { DeleteTorrentData(i, deleteFinishedFile); i.TorrentUploaded = 0; i.SeedSeconds = 0; i.SeedingComplete = false; i.UploadSpeed = 0; i.IsSeeding = false; i.TorrentInfo = null; }
            else if (deleteFinishedFile && i.State == DownloadState.Finished && !string.IsNullOrEmpty(i.TargetPath)) TryDelete(i.TargetPath!);
            i.TargetPath = null;
            i.Downloaded = 0;
            i.Speed = 0; i.Eta = null; i.Segments = null; i.Connections = 0;
            i.Error = null; i.Detail = null; i.RetryCount = 0; i.RetryAt = null; i.FinishedAt = null; i.ForceStart = false;
            i.State = DownloadState.Queued;
            i.RefreshStatusText();
        }
        _dirty = true;
        Wake();
    }

    /// <summary>Removes links from the list. Optionally deletes partial data and finished files from disk.</summary>
    public async Task RemoveItemsAsync(IEnumerable<DownloadItem> items, bool deleteFiles)
    {
        var list = items.ToList();
        await StopAndWait(list).ConfigureAwait(false);
        List.RemoveItems(list);
        foreach (var i in list)
        {
            DeletePartial(i);
            if (i.Kind == DownloadKind.Torrent) DeleteTorrentData(i, deleteFiles);
            else if (deleteFiles && !string.IsNullOrEmpty(i.TargetPath)) TryDelete(i.TargetPath!);
        }
        _dirty = true;
    }

    public async Task RemovePackagesAsync(IEnumerable<DownloadPackage> pkgs, bool deleteFiles)
    {
        var items = new List<DownloadItem>();
        foreach (var p in pkgs) lock (p.Items) items.AddRange(p.Items);
        await RemoveItemsAsync(items, deleteFiles).ConfigureAwait(false);
    }

    public void ClearFinished()
    {
        var done = List.SnapshotItems().Where(i => i.State is DownloadState.Finished or DownloadState.Skipped).ToList();
        if (done.Count > 0) List.RemoveItems(done);
        _dirty = true;
    }

    public void SetPriority(IEnumerable<DownloadItem> items, LinkPriority p)
    {
        foreach (var i in items) i.Priority = p;
        _dirty = true;
    }

    /// <summary>Renames the file (and moves partial/finished data if it already exists).</summary>
    public bool Rename(DownloadItem item, string newName, out string? error)
    {
        error = null;
        newName = FileNameUtil.Sanitize(newName, "");
        if (newName.Length == 0) { error = "Invalid file name"; return false; }
        if (IsItemRunning(item)) { error = "Stop the download first"; return false; }
        try
        {
            if (!string.IsNullOrEmpty(item.TargetPath))
            {
                var dir = Path.GetDirectoryName(item.TargetPath)!;
                var np = Path.Combine(dir, newName);
                if (!string.Equals(np, item.TargetPath, StringComparison.OrdinalIgnoreCase) && (File.Exists(np) || File.Exists(np + ".part")))
                { error = "A file with that name already exists"; return false; }
                if (File.Exists(item.TargetPath)) File.Move(item.TargetPath, np);
                var op = DownloadJob.PartPath(item.TargetPath);
                if (File.Exists(op)) File.Move(op, DownloadJob.PartPath(np));
                var os = DownloadJob.StatePath(item.TargetPath);
                if (File.Exists(os))
                {
                    // the state file stores the target path; it will be invalidated and the part restarted – safer than editing it
                    TryDelete(os);
                    TryDelete(DownloadJob.PartPath(np));
                }
                item.TargetPath = np;
            }
            item.FileName = newName;
            _dirty = true;
            return true;
        }
        catch (Exception ex) { error = ex.Message; return false; }
    }

    /// <summary>Removes the engine's resume data and, optionally, the downloaded files (single file or the torrent's folder).</summary>
    private void DeleteTorrentData(DownloadItem i, bool deleteFiles)
    {
        try
        {
            if (deleteFiles && !string.IsNullOrEmpty(i.TargetPath))
            {
                if (Directory.Exists(i.TargetPath)) Directory.Delete(i.TargetPath, true);
                else TryDelete(i.TargetPath!);
            }
            if (!string.IsNullOrEmpty(i.InfoHash))
            {
                foreach (var f in Directory.EnumerateFiles(AppPaths.File("torrent-cache"), "*" + i.InfoHash + "*", SearchOption.AllDirectories)) TryDelete(f);
                if (deleteFiles && !string.IsNullOrEmpty(i.TorrentFilePath)) TryDelete(i.TorrentFilePath!);
            }
            if (deleteFiles) i.TorrentFilePath = null;
        }
        catch (Exception ex) { Log.Warn("Could not delete torrent data: " + ex.Message); }
    }

    private static void TryDelete(string p) { try { if (File.Exists(p)) File.Delete(p); } catch { } }

    private static void DeletePartial(DownloadItem i)
    {
        if (string.IsNullOrEmpty(i.TargetPath)) return;
        TryDelete(DownloadJob.PartPath(i.TargetPath!));
        TryDelete(DownloadJob.StatePath(i.TargetPath!));
        TryDelete(DownloadJob.StatePath(i.TargetPath!) + ".tmp");
    }

    // ------------------------------------------------------------ scheduling

    private void Pump()
    {
        if (_disposed) return;
        lock (_pumpLock) PumpLocked();
    }

    private void PumpLocked()
    {
        var now = DateTime.Now;
        bool allowed = IsRunning && ScheduleAllowsDownloads(now);
        GlobalLimiter.BytesPerSecond = ComputeSpeedLimit(now);      // make sure a new job never starts unthrottled
        var items = List.SnapshotItems();

        int normalActive;
        var perHost = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        lock (_runLock)
        {
            normalActive = _running.Values.Count(r => !r.Force && !IsSeedingRun(r));
            foreach (var r in _running.Values.Where(r => !IsSeedingRun(r))) perHost[r.Job.Item.Host] = perHost.GetValueOrDefault(r.Job.Item.Host) + 1;
        }

        var candidates = items.Where(i => i.Enabled
                                          && (i.State == DownloadState.Queued || (i.State == DownloadState.Waiting && i.RetryAt <= now))
                                          && !IsItemRunning(i)).ToList();
        // forced first, then by priority; OrderBy is stable so list order is preserved
        var ordered = candidates.OrderByDescending(i => i.ForceStart).ThenByDescending(i => (int)i.Priority).ToList();
        foreach (var c in ordered)
        {
            if (!c.ForceStart)
            {
                if (!allowed) continue;
                if (normalActive >= _s.MaxConcurrentDownloads) continue;
                int hostLimit = _s.MaxDownloadsPerHost;
                if (hostLimit > 0 && perHost.GetValueOrDefault(c.Host) >= hostLimit) continue;
            }
            if (!StartJob(c)) continue;
            if (!c.ForceStart) normalActive++;
            perHost[c.Host] = perHost.GetValueOrDefault(c.Host) + 1;
        }
    }

    private static DownloadKind ResolveKind(DownloadItem i)
    {
        if (TorrentLinks.IsMagnet(i.Url) || !string.IsNullOrEmpty(i.TorrentFilePath)) return DownloadKind.Torrent;
        if (Uri.TryCreate(i.Url, UriKind.Absolute, out var u))
        {
            if (u.Scheme is "ftp" or "ftps") return DownloadKind.Ftp;
            if (u.AbsolutePath.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase)) return DownloadKind.Hls;
            if (u.AbsolutePath.EndsWith(".torrent", StringComparison.OrdinalIgnoreCase)) return DownloadKind.Torrent;
        }
        return i.Kind;
    }

    public RequestContext BuildRequestContext(DownloadItem item)
    {
        var rc = new RequestContext
        {
            UserAgent = _s.UserAgent,
            Referer = item.Referer ?? item.SourceUrl,
            Cookie = item.Cookies,
            Headers = new List<string>(item.ExtraHeaders)
        };
        if (!string.IsNullOrEmpty(item.AuthUser)) { rc.User = item.AuthUser; rc.Password = item.GetAuthPassword(); }
        else
        {
            var acc = _accounts.Find(item.Host);
            if (acc != null && !string.IsNullOrEmpty(acc.Username)) { rc.User = acc.Username; rc.Password = acc.Password; }
        }
        return rc;
    }

    private string ResolveFolder(DownloadItem item)
    {
        var pkg = item.Package;
        if (pkg != null && !string.IsNullOrWhiteSpace(pkg.Folder)) return pkg.Folder;
        return _s.DownloadFolder;
    }

    private bool StartJob(DownloadItem item, bool seedOnly = false)
    {
        Running? run = null;
        lock (_runLock)
        {
            if (_running.ContainsKey(item.Id)) return false;
            item.Kind = ResolveKind(item);
            var ctx = new JobContext
            {
                Item = item,
                Folder = ResolveFolder(item),
                Http = _http,
                Request = BuildRequestContext(item),
                GlobalLimiter = GlobalLimiter,
                ItemLimiter = item.SpeedLimit > 0 ? new RateLimiter { BytesPerSecond = item.SpeedLimit } : null,
                MaxConnections = item.MaxConnections > 0 ? item.MaxConnections : _s.MaxConnectionsPerDownload,
                MinSegmentSize = _s.MinSegmentSizeKB * 1024L,
                MaxRetries = _s.MaxRetriesPerConnection,
                ConnectTimeout = TimeSpan.FromSeconds(_s.ConnectTimeoutSeconds),
                ReadTimeout = TimeSpan.FromSeconds(_s.ReadTimeoutSeconds),
                ExistsPolicy = _s.FileExists,
                SetFileTime = _s.SetFileTimeFromServer,
                IsPathReserved = path => IsReservedByOther(item, path),
                Settings = _s,
                Torrent = Torrents
            };
            DownloadJob job = item.Kind switch
            {
                DownloadKind.Hls => new HlsDownloadJob(ctx),
                DownloadKind.Ftp => new FtpDownloadJob(ctx),
                DownloadKind.Torrent => new TorrentDownloadJob(ctx) { SeedOnly = seedOnly },
                _ => new HttpDownloadJob(ctx)
            };
            run = new Running { Job = job, Cts = new CancellationTokenSource(), Force = item.ForceStart || seedOnly, SeedOnly = seedOnly, Counted = Math.Max(0, item.Downloaded), LastTicks = Environment.TickCount64 };
            _running[item.Id] = run;
        }
        item.Error = null;
        item.RetryAt = null;
        if (!seedOnly) item.State = DownloadState.Connecting;
        var r = run!;
        if (r.Job is TorrentDownloadJob tj)
        {
            // the files are complete: mark the link finished now, the job carries on seeding
            tj.PayloadCompleted += () =>
            {
                r.EarlyFinished = true;
                r.FinishTask = Task.Run(async () =>
                {
                    await FinishItem(item, tj.BytesDone).ConfigureAwait(false);
                    CheckQueueFinished();          // seeding does not keep the queue "running"
                });
            };
        }
        r.Task = Task.Run(async () =>
        {
            JobResult result;
            try { result = await r.Job.RunAsync(r.Cts.Token).ConfigureAwait(false); }
            catch (Exception ex) { Log.Error("Job crashed", ex); result = new JobResult(JobOutcome.Failed, ex.Message, false); }
            await OnJobDone(item, r, result).ConfigureAwait(false);
        });
        return true;
    }

    private bool IsReservedByOther(DownloadItem self, string path)
    {
        foreach (var i in List.SnapshotItems())
        {
            if (ReferenceEquals(i, self) || string.IsNullOrEmpty(i.TargetPath)) continue;
            if (i.State == DownloadState.Finished) continue;
            if (string.Equals(i.TargetPath, path, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    private async Task OnJobDone(DownloadItem item, Running r, JobResult res)
    {
        // A completed job keeps its slot until hash check / extraction are done, so the queue is not
        // reported finished (and the app cannot exit) while post-processing is still running.
        if (res.Outcome != JobOutcome.Completed) lock (_runLock) _running.Remove(item.Id);
        long bytes = r.Job.BytesDone;
        CountBytes(r, bytes);
        item.Speed = 0; item.Eta = null; item.Connections = 0; item.Segments = null;
        item.ForceStart = false;
        _dirty = true;
        if (r.FinishTask != null) { try { await r.FinishTask.ConfigureAwait(false); } catch (Exception ex) { Log.Error("Finishing torrent failed", ex); } }
        bool keepFinished = r.EarlyFinished || (r.SeedOnly && res.Outcome != JobOutcome.Failed);
        if (r.Job is TorrentDownloadJob) { item.UploadSpeed = 0; item.IsSeeding = false; }

        switch (res.Outcome)
        {
            case JobOutcome.Completed:
                {
                    item.Downloaded = item.TotalSize >= 0 ? item.TotalSize : bytes;
                    item.SizeEstimated = false;
                    try { if (!keepFinished) await FinishItem(item, bytes).ConfigureAwait(false); }
                    finally
                    {
                        lock (_runLock) _running.Remove(item.Id);
                        item.Segments = null; item.Speed = 0; item.Connections = 0;
                    }
                    if (r.Job is TorrentDownloadJob && _s.TorrentRemoveWhenSeeded && item.SeedingComplete && item.State == DownloadState.Finished) List.RemoveItems(new[] { item });
                    break;
                }
            case JobOutcome.Stopped:
                if (keepFinished) break;               // seeding was stopped: the download itself stays finished
                item.Downloaded = bytes > 0 ? bytes : item.Downloaded;
                if (r.Removing) break;
                item.State = r.StoppedBySchedule ? DownloadState.Queued : DownloadState.Stopped;
                break;
            case JobOutcome.Offline:
                item.State = DownloadState.Offline;
                item.Availability = Availability.Offline;
                item.Error = res.Error;
                break;
            case JobOutcome.Skipped:
                item.State = DownloadState.Skipped;
                item.Error = res.Error;
                break;
            default:
                if (r.EarlyFinished) { item.Detail = "seeding stopped: " + res.Error; break; }
                item.Downloaded = bytes > 0 ? bytes : item.Downloaded;
                item.Error = res.Error;
                if (res.Retryable && item.RetryCount < _s.AutoRetryCount)
                {
                    item.RetryCount++;
                    item.RetryAt = DateTime.Now.AddSeconds(_s.AutoRetryDelaySeconds);
                    item.State = DownloadState.Waiting;
                    Log.Info($"[{item.DisplayName}] {res.Error} – retry {item.RetryCount}/{_s.AutoRetryCount}");
                }
                else
                {
                    item.State = DownloadState.Failed;
                    Log.Warn($"[{item.DisplayName}] failed: {res.Error}");
                    try { ItemFailed?.Invoke(item); } catch { }
                }
                break;
        }
        item.RefreshStatusText();
        _dirty = true;          // set again at the very end: a save that ran during post-processing must not hide the final state
        CheckQueueFinished();
        Wake();
    }

    private async Task FinishItem(DownloadItem item, long bytes)
    {
        var path = item.TargetPath;
        // hash verification
        if (_s.VerifyHashes && !string.IsNullOrEmpty(item.ExpectedHash) && !HashVerifier.TryParse(item.ExpectedHash, out _, out _))
            item.Detail = "checksum ignored (unrecognised format)";
        else if (_s.VerifyHashes && !string.IsNullOrEmpty(item.ExpectedHash) && !string.IsNullOrEmpty(path) && File.Exists(path))
        {
            item.State = DownloadState.Processing;
            item.Detail = "Verifying checksum…";
            try
            {
                var (ok, actual) = await HashVerifier.VerifyAsync(path, item.ExpectedHash!, CancellationToken.None,
                    p => item.Detail = $"Verifying checksum {p:P0}").ConfigureAwait(false);
                if (!ok)
                {
                    item.Detail = null;
                    item.State = DownloadState.Failed;
                    item.Error = $"Checksum mismatch (got {actual})";
                    try { ItemFailed?.Invoke(item); } catch { }
                    return;
                }
                item.Detail = "checksum OK";
            }
            catch (Exception ex) { item.Detail = "checksum could not be verified"; Log.Warn("Hash verification error: " + ex.Message); }
        }

        item.FinishedAt = DateTime.Now;
        item.RetryCount = 0;
        item.State = DownloadState.Finished;
        _finishedThisRun++;
        History.Add(new HistoryEntry
        {
            FileName = item.FileName ?? item.DisplayName,
            Path = path ?? "",
            Url = item.Url,
            Size = item.TotalSize >= 0 ? item.TotalSize : bytes,
            FinishedAt = item.FinishedAt.Value,
            Package = item.Package?.Name ?? ""
        });
        try { ItemFinished?.Invoke(item); } catch (Exception ex) { Log.Error("ItemFinished handler", ex); }

        if (item.StopMark) { item.StopMark = false; Stop(); }

        var pkg = item.Package;
        if (pkg != null) await MaybeFinishPackage(pkg).ConfigureAwait(false);
    }

    private async Task MaybeFinishPackage(DownloadPackage pkg)
    {
        DownloadItem[] items;
        lock (pkg.Items) items = pkg.Items.ToArray();
        var relevant = items.Where(i => i.Enabled).ToArray();
        if (relevant.Length == 0 || relevant.Any(i => i.State != DownloadState.Finished)) return;
        // two last files finishing at the same moment must not both run package completion
        if (!_finishing.TryAdd(pkg.Id, 0)) return;
        try
        {
            try { PackageFinished?.Invoke(pkg); } catch { }

            bool hasArchive = relevant.Any(i => !string.IsNullOrEmpty(i.TargetPath) && Extractor.IsArchive(i.TargetPath!));
            if (!hasArchive || pkg.Extracted) return;
            if (!(pkg.ExtractAfter || _s.AutoExtract)) return;
            await ExtractPackageCoreAsync(pkg).ConfigureAwait(false);
        }
        finally { _finishing.TryRemove(pkg.Id, out _); }
    }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, byte> _finishing = new();

    public async Task ExtractPackageAsync(DownloadPackage pkg)
    {
        if (!_finishing.TryAdd(pkg.Id, 0)) return;       // already being processed
        try { await ExtractPackageCoreAsync(pkg).ConfigureAwait(false); }
        finally { _finishing.TryRemove(pkg.Id, out _); }
    }

    private async Task ExtractPackageCoreAsync(DownloadPackage pkg)
    {
        try
        {
            pkg.ExtractStatus = "Extracting…";
            var (ok, status) = await PackageProcessor.ExtractPackageAsync(pkg, _s, CancellationToken.None, st => { pkg.ExtractStatus = st; }).ConfigureAwait(false);
            pkg.ExtractStatus = status;
            if (ok) pkg.Extracted = true;
            PackageProcessed?.Invoke(status, pkg);
        }
        catch (Exception ex)
        {
            pkg.ExtractStatus = "Extraction failed: " + ex.Message;
            Log.Error("Extraction failed", ex);
        }
        _dirty = true;
    }

    private void CheckQueueFinished()
    {
        if (!IsRunning) return;
        if (RunningCount > 0) return;
        foreach (var i in List.SnapshotItems())
        {
            if (!i.Enabled) continue;
            if (i.State is DownloadState.Queued or DownloadState.Waiting or DownloadState.Connecting or DownloadState.Downloading or DownloadState.Processing) return;
        }
        IsRunning = false;
        if (_finishedThisRun > 0)
        {
            _finishedThisRun = 0;
            try { QueueFinished?.Invoke(); } catch (Exception ex) { Log.Error("QueueFinished handler", ex); }
        }
    }

    // ------------------------------------------------------------ periodic tick

    private void Tick()
    {
        var now = DateTime.Now;
        _tickCounter++;

        // limits & schedule
        long limit = ComputeSpeedLimit(now);
        GlobalLimiter.BytesPerSecond = limit;
        EffectiveSpeedLimit = limit;
        bool allowed = ScheduleAllowsDownloads(now);
        ScheduleBlocked = !allowed;

        List<Running> rs;
        lock (_runLock) rs = _running.Values.ToList();

        if (IsRunning && !allowed)
        {
            foreach (var r in rs)
                if (!r.Force && !r.StoppedBySchedule) { r.StoppedBySchedule = true; r.Cts.Cancel(); }
        }

        long totalSpeed = 0;
        long ticks = Environment.TickCount64;
        foreach (var r in rs)
        {
            var item = r.Job.Item;
            long b = r.Job.BytesDone;
            double dt = Math.Max(0.05, (ticks - r.LastTicks) / 1000.0);
            double inst = Math.Max(0, (b - r.LastBytes) / dt);
            r.SpeedEma = r.SpeedEma <= 0 ? inst : r.SpeedEma * 0.65 + inst * 0.35;
            r.LastBytes = b; r.LastTicks = ticks;

            CountBytes(r, b);
            if (item.State == DownloadState.Connecting && b > 0) item.State = DownloadState.Downloading;
            item.Downloaded = b;
            long sp = item.State == DownloadState.Downloading ? (long)r.SpeedEma : 0;
            item.Speed = sp;
            totalSpeed += sp;
            item.Connections = r.Job.ActiveConnections;
            if (sp > 0 && item.TotalSize > b) item.Eta = TimeSpan.FromSeconds((double)(item.TotalSize - b) / sp); else item.Eta = null;
            if (_tickCounter % 2 == 0) item.Segments = r.Job.GetSegments();
        }
        if (_lifetimeDirty && _tickCounter % 20 == 0) { _lifetimeDirty = false; _s.Touch(); }       // persist the lifetime total every ~5 s
        TotalUploadSpeed = rs.Where(r => r.Job is TorrentDownloadJob).Sum(r => r.Job.Item.UploadSpeed);
        if (rs.Count > 0 && Torrents.ActiveCount > 0) _ = Torrents.RefreshRatesAsync();

        // waiting items: refresh the "retry in Ns" text
        var all = List.SnapshotItems();
        long remaining = 0;
        bool unknown = false;
        foreach (var i in all)
        {
            if (i.State == DownloadState.Waiting) i.RefreshStatusText();
            if (i.Enabled && i.State is not (DownloadState.Finished or DownloadState.Skipped or DownloadState.Offline or DownloadState.Failed))
            {
                if (i.TotalSize >= 0) remaining += Math.Max(0, i.TotalSize - i.Downloaded); else unknown = true;
            }
        }
        TotalSpeed = totalSpeed;
        ActiveCount = rs.Count;
        RemainingBytes = remaining;
        QueueEta = !unknown && totalSpeed > 0 && remaining > 0 ? TimeSpan.FromSeconds((double)remaining / totalSpeed) : null;

        foreach (var p in List.SnapshotPackages()) p.Refresh();

        Pump();

        if (_dirty && Environment.TickCount64 - _lastSaveTicks > 3000)
        {
            _lastSaveTicks = Environment.TickCount64;
            SaveNow();
        }
    }
}
