using System.Text.Json.Serialization;

namespace Fetchly.Core;

public enum DownloadKind { Http, Hls, Ftp, Torrent }

public enum DownloadState
{
    Queued, Connecting, Downloading, Waiting, Stopped, Processing, Finished, Failed, Offline, Skipped
}

public enum Availability { Unknown, Checking, Online, Offline, Error }

public enum LinkPriority { Lowest = -2, Low = -1, Normal = 0, High = 1, Highest = 2 }

public enum FileExistsPolicy { AutoRename, Overwrite, Skip }

public sealed class SegmentInfo
{
    public long Start { get; set; }
    public long End { get; set; }       // inclusive; long.MaxValue when unknown
    public long Written { get; set; }   // next byte offset to be written
}

/// <summary>One downloadable link (JDownloader calls this a "link"/"file").</summary>
public sealed class DownloadItem : ObservableObject
{
    // ---- persisted ----
    public Guid Id { get; set; } = Guid.NewGuid();

    private string _url = "";
    public string Url { get => _url; set { if (Set(ref _url, value)) Raise(nameof(Host)); } }

    public string? Referer { get; set; }
    public string? Cookies { get; set; }
    public List<string> ExtraHeaders { get; set; } = new();
    public string? AuthUser { get; set; }
    public string AuthPasswordEnc { get; set; } = "";
    public string? SourceUrl { get; set; }
    public string? ContentType { get; set; }
    public string? ExpectedHash { get; set; }          // "sha256:abcd..." | "md5:..." | "sha1:..." | "crc32:..."
    public string? Comment { get; set; }
    public int MaxConnections { get; set; }            // 0 = use global
    public long SpeedLimit { get; set; }               // bytes/s, 0 = none
    public DateTime AddedAt { get; set; } = DateTime.Now;
    public DateTime? FinishedAt { get; set; }
    public int RetryCount { get; set; }
    public bool SizeEstimated { get; set; }

    // ---- torrents (persisted) ----
    /// <summary>Local copy of the .torrent metadata (so the torrent can resume without the original source).</summary>
    public string? TorrentFilePath { get; set; }
    public string? InfoHash { get; set; }
    /// <summary>Bytes uploaded to other peers, cumulative over all sessions.</summary>
    public long TorrentUploaded { get; set; }
    /// <summary>Seconds spent seeding, cumulative over all sessions.</summary>
    public long SeedSeconds { get; set; }
    /// <summary>True when the seeding goal was reached (or the user ended seeding); seeding is not resumed automatically.</summary>
    public bool SeedingComplete { get; set; }
    public SeedMode? SeedModeOverride { get; set; }
    public double? SeedRatioOverride { get; set; }
    public double? SeedMinutesOverride { get; set; }
    /// <summary>Indices of torrent files the user chose not to download.</summary>
    public List<int> TorrentSkippedFiles { get; set; } = new();

    private string? _fileName;
    public string? FileName { get => _fileName; set { if (Set(ref _fileName, value)) Raise(nameof(DisplayName)); } }

    private string? _targetPath;
    public string? TargetPath { get => _targetPath; set => Set(ref _targetPath, value); }

    private long _totalSize = -1;
    public long TotalSize { get => _totalSize; set { if (Set(ref _totalSize, value)) RaiseMany(nameof(Progress), nameof(SizeText)); } }

    private long _downloaded;
    public long Downloaded { get => _downloaded; set { if (Set(ref _downloaded, value)) RaiseMany(nameof(Progress), nameof(SizeText)); } }

    private DownloadState _state = DownloadState.Queued;
    public DownloadState State { get => _state; set { if (Set(ref _state, value)) RaiseMany(nameof(Progress), nameof(IsActive), nameof(IsFinished), nameof(StatusText), nameof(SizeText)); } }

    private string? _error;
    public string? Error { get => _error; set { if (Set(ref _error, value)) Raise(nameof(StatusText)); } }

    private LinkPriority _priority = LinkPriority.Normal;
    public LinkPriority Priority { get => _priority; set => Set(ref _priority, value); }

    private bool _enabled = true;
    public bool Enabled { get => _enabled; set => Set(ref _enabled, value); }

    private Availability _availability = Availability.Unknown;
    public Availability Availability { get => _availability; set => Set(ref _availability, value); }

    private bool _resumeSupported;
    public bool ResumeSupported { get => _resumeSupported; set => Set(ref _resumeSupported, value); }

    private DownloadKind _kind = DownloadKind.Http;
    public DownloadKind Kind { get => _kind; set { if (Set(ref _kind, value)) Raise(nameof(IsTorrent)); } }

    // ---- runtime only ----
    private long _speed;
    [JsonIgnore] public long Speed { get => _speed; set { if (Set(ref _speed, value)) Raise(nameof(SpeedText)); } }

    private TimeSpan? _eta;
    [JsonIgnore] public TimeSpan? Eta { get => _eta; set { if (Set(ref _eta, value)) Raise(nameof(EtaText)); } }

    private int _connections;
    [JsonIgnore] public int Connections { get => _connections; set => Set(ref _connections, value); }

    private SegmentInfo[]? _segments;
    [JsonIgnore] public SegmentInfo[]? Segments { get => _segments; set => Set(ref _segments, value); }

    private DateTime? _retryAt;
    [JsonIgnore] public DateTime? RetryAt { get => _retryAt; set { if (Set(ref _retryAt, value)) Raise(nameof(StatusText)); } }

    private string? _detail;
    [JsonIgnore] public string? Detail { get => _detail; set { if (Set(ref _detail, value)) Raise(nameof(StatusText)); } }

    private long _uploadSpeed;
    [JsonIgnore] public long UploadSpeed { get => _uploadSpeed; set { if (Set(ref _uploadSpeed, value)) Raise(nameof(UploadSpeedText)); } }
    private string? _torrentInfo;
    /// <summary>Peers, ratio, uploaded, seeding time … shown in the details panel for torrents.</summary>
    [JsonIgnore] public string? TorrentInfo { get => _torrentInfo; set => Set(ref _torrentInfo, value); }
    private bool _isSeeding;
    [JsonIgnore] public bool IsSeeding { get => _isSeeding; set { if (Set(ref _isSeeding, value)) Raise(nameof(StatusText)); } }
    [JsonIgnore] public string UploadSpeedText => Fmt.Speed(_uploadSpeed);
    [JsonIgnore] public bool IsTorrent => _kind == DownloadKind.Torrent;

    [JsonIgnore] public bool ForceStart { get; set; }
    [JsonIgnore] public bool StopMark { get; set; }
    [JsonIgnore] public DownloadPackage? Package { get; set; }

    // ---- computed ----
    [JsonIgnore] public string Host
    {
        get
        {
            try
            {
                if (_url.StartsWith("magnet:", StringComparison.OrdinalIgnoreCase)) return "BitTorrent";
                return Uri.TryCreate(_url, UriKind.Absolute, out var u) ? u.Host : "";
            }
            catch { return ""; }
        }
    }

    [JsonIgnore] public string DisplayName
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(_fileName)) return _fileName!;
            return Uri.TryCreate(_url, UriKind.Absolute, out var u) ? FileNameUtil.FromUri(u) : _url;
        }
    }

    [JsonIgnore] public double Progress
    {
        get
        {
            if (_state == DownloadState.Finished) return 1;
            if (_totalSize > 0) return Math.Clamp((double)_downloaded / _totalSize, 0, 1);
            return 0;
        }
    }

    [JsonIgnore] public bool IsActive => _state is DownloadState.Connecting or DownloadState.Downloading or DownloadState.Processing;
    [JsonIgnore] public bool IsFinished => _state == DownloadState.Finished;
    [JsonIgnore] public string SizeText => _totalSize >= 0
        ? (_state == DownloadState.Finished ? Fmt.Bytes(_totalSize) : (SizeEstimated ? "~" : "") + $"{Fmt.Bytes(_downloaded)} / {Fmt.Bytes(_totalSize)}")
        : (_downloaded > 0 ? Fmt.Bytes(_downloaded) : "");
    [JsonIgnore] public string SpeedText => Fmt.Speed(_speed);
    [JsonIgnore] public string EtaText => Fmt.Eta(_eta);

    [JsonIgnore] public string StatusText
    {
        get
        {
            switch (_state)
            {
                case DownloadState.Queued: return Enabled ? "Queued" : "Disabled";
                case DownloadState.Connecting: return string.IsNullOrEmpty(_detail) ? "Connecting…" : _detail!;
                case DownloadState.Downloading: return string.IsNullOrEmpty(_detail) ? "Downloading" : _detail!;
                case DownloadState.Waiting:
                    if (_retryAt is { } t)
                    {
                        var s = (int)Math.Max(0, (t - DateTime.Now).TotalSeconds);
                        return $"Retry in {s}s" + (string.IsNullOrEmpty(_error) ? "" : $" – {_error}");
                    }
                    return "Waiting";
                case DownloadState.Stopped: return "Stopped";
                case DownloadState.Processing: return string.IsNullOrEmpty(_detail) ? "Processing…" : _detail!;
                case DownloadState.Finished: return string.IsNullOrEmpty(_detail) ? "Finished" : "Finished – " + _detail;
                case DownloadState.Failed: return string.IsNullOrEmpty(_error) ? "Failed" : "Failed – " + _error;
                case DownloadState.Offline: return "Offline" + (string.IsNullOrEmpty(_error) ? "" : " – " + _error);
                case DownloadState.Skipped: return "Skipped – " + (_error ?? "file exists");
            }
            return "";
        }
    }

    public void RefreshStatusText() => Raise(nameof(StatusText));

    public string? GetAuthPassword() => Secret.Unprotect(AuthPasswordEnc);
    public void SetAuth(string? user, string? password)
    {
        AuthUser = string.IsNullOrEmpty(user) ? null : user;
        AuthPasswordEnc = Secret.Protect(password);
    }

    public bool IsUnfinishedAndEnabled => Enabled && State != DownloadState.Finished && State != DownloadState.Skipped && State != DownloadState.Offline;
}

/// <summary>A group of links sharing a name and destination folder.</summary>
public sealed class DownloadPackage : ObservableObject
{
    public Guid Id { get; set; } = Guid.NewGuid();

    private string _name = "Package";
    public string Name { get => _name; set => Set(ref _name, value); }

    private string _folder = "";
    public string Folder { get => _folder; set => Set(ref _folder, value); }

    private string? _comment;
    public string? Comment { get => _comment; set => Set(ref _comment, value); }

    private bool _extractAfter;
    public bool ExtractAfter { get => _extractAfter; set => Set(ref _extractAfter, value); }

    public List<string> Passwords { get; set; } = new();
    public string? AutoKey { get; set; }
    public string? ExtractStatus { get; set; }
    public bool Extracted { get; set; }
    public List<DownloadItem> Items { get; set; } = new();

    // --- aggregates (runtime) ---
    private int _count, _finished;
    private long _total, _downloaded, _speed;
    private double _progress;
    private TimeSpan? _eta;
    private string _summary = "";

    [JsonIgnore] public int Count { get => _count; private set => Set(ref _count, value); }
    [JsonIgnore] public int FinishedCount { get => _finished; private set => Set(ref _finished, value); }
    [JsonIgnore] public long TotalSize { get => _total; private set => Set(ref _total, value); }
    [JsonIgnore] public long Downloaded { get => _downloaded; private set => Set(ref _downloaded, value); }
    [JsonIgnore] public long Speed { get => _speed; private set { if (Set(ref _speed, value)) Raise(nameof(SpeedText)); } }
    [JsonIgnore] public double Progress { get => _progress; private set => Set(ref _progress, value); }
    [JsonIgnore] public TimeSpan? Eta { get => _eta; private set { if (Set(ref _eta, value)) Raise(nameof(EtaText)); } }
    [JsonIgnore] public string Summary { get => _summary; private set => Set(ref _summary, value); }
    [JsonIgnore] public string SpeedText => Fmt.Speed(_speed);
    [JsonIgnore] public string EtaText => Fmt.Eta(_eta);
    [JsonIgnore] public string SizeText => _total > 0 ? $"{Fmt.Bytes(_downloaded)} / {Fmt.Bytes(_total)}" : (_downloaded > 0 ? Fmt.Bytes(_downloaded) : "");
    private string _linkSummary = "";
    /// <summary>Used by the link grabber: "12 links · 10 online · 2 offline".</summary>
    [JsonIgnore] public string LinkSummary { get => _linkSummary; private set => Set(ref _linkSummary, value); }

    private bool _isExpanded = true;
    public bool IsExpanded { get => _isExpanded; set => Set(ref _isExpanded, value); }

    /// <summary>Recompute totals from items. Cheap; call from the manager tick.</summary>
    public void Refresh()
    {
        DownloadItem[] items;
        lock (Items) items = Items.ToArray();
        int fin = 0, online = 0, active = 0, failed = 0;
        long total = 0, done = 0, speed = 0;
        bool allKnown = true;
        foreach (var i in items)
        {
            if (i.State == DownloadState.Finished) fin++;
            if (i.State == DownloadState.Failed) failed++;
            if (i.IsActive) active++;
            if (i.Availability == Availability.Online) online++;
            if (i.TotalSize >= 0) total += i.TotalSize; else if (i.State != DownloadState.Finished) allKnown = false;
            done += i.State == DownloadState.Finished && i.TotalSize >= 0 ? i.TotalSize : i.Downloaded;
            speed += i.Speed;
        }
        Count = items.Length;
        FinishedCount = fin;
        TotalSize = total;
        Downloaded = done;
        Speed = speed;
        Progress = total > 0 ? Math.Clamp((double)done / total, 0, 1) : (items.Length > 0 && fin == items.Length ? 1 : 0);
        Eta = speed > 0 && allKnown && total > done ? TimeSpan.FromSeconds((double)(total - done) / speed) : null;
        var parts = new List<string> { $"{fin}/{items.Length} finished" };
        if (active > 0) parts.Add($"{active} active");
        if (failed > 0) parts.Add($"{failed} failed");
        if (!string.IsNullOrEmpty(ExtractStatus)) parts.Add(ExtractStatus!);
        Summary = string.Join(" · ", parts);
        int offline = items.Count(i => i.Availability == Availability.Offline);
        var ls = new List<string> { items.Length == 1 ? "1 link" : $"{items.Length} links" };
        if (online > 0) ls.Add($"{online} online");
        if (offline > 0) ls.Add($"{offline} offline");
        if (total > 0) ls.Add(Fmt.Bytes(total));
        LinkSummary = string.Join(" · ", ls);
        Raise(nameof(SizeText));
    }
}

public sealed class HistoryEntry
{
    public string FileName { get; set; } = "";
    public string Path { get; set; } = "";
    public string Url { get; set; } = "";
    public long Size { get; set; }
    public DateTime FinishedAt { get; set; }
    public string Package { get; set; } = "";
    public string SizeText => Fmt.Bytes(Size);
}
