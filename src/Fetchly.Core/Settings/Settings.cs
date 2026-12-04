using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Fetchly.Core;

public enum ProxyMode { None, System, Custom }
public enum ProxyType { Http, Socks5 }
public enum AfterQueueAction { None, ExitApp, Sleep, Hibernate, Shutdown }
/// <summary>When a finished torrent stops seeding.</summary>
public enum SeedMode { Never, Ratio, Time, RatioOrTime, RatioAndTime, Forever }
public enum TorrentEncryptionMode { Prefer, Require, Disable }

// ----------------------------------------------------------------- rules

public enum RuleField { FileName, Url, Host, Extension, Size, Category, Availability, SourceUrl }
public enum RuleOp { Contains, NotContains, Equals, NotEquals, StartsWith, EndsWith, Regex, NotRegex, GreaterThan, LessThan }
public enum FilterMode { Exclude, IncludeOnly }

public sealed record LinkInfo(string Url, string Host, string FileName, long Size, Availability Availability, string? SourceUrl)
{
    public string Extension => Path.GetExtension(FileName).TrimStart('.').ToLowerInvariant();
    public FileCategory Category => FileNameUtil.CategoryOf(FileName);
}

public sealed class RuleCondition
{
    public RuleField Field { get; set; } = RuleField.FileName;
    public RuleOp Op { get; set; } = RuleOp.Contains;
    public string Value { get; set; } = "";

    public bool Matches(LinkInfo l)
    {
        if (Field == RuleField.Size)
        {
            var want = Fmt.ParseSize(Value);
            if (want == null || l.Size < 0) return Op is RuleOp.NotEquals or RuleOp.NotContains or RuleOp.NotRegex;
            return Op switch
            {
                RuleOp.GreaterThan => l.Size > want,
                RuleOp.LessThan => l.Size < want,
                RuleOp.Equals => l.Size == want,
                RuleOp.NotEquals => l.Size != want,
                _ => false
            };
        }

        string actual = Field switch
        {
            RuleField.FileName => l.FileName,
            RuleField.Url => l.Url,
            RuleField.Host => l.Host,
            RuleField.Extension => l.Extension,
            RuleField.Category => l.Category.ToString(),
            RuleField.Availability => l.Availability.ToString(),
            RuleField.SourceUrl => l.SourceUrl ?? "",
            _ => ""
        };
        var cmp = StringComparison.OrdinalIgnoreCase;
        try
        {
            return Op switch
            {
                RuleOp.Contains => actual.Contains(Value, cmp),
                RuleOp.NotContains => !actual.Contains(Value, cmp),
                RuleOp.Equals => actual.Equals(Value, cmp),
                RuleOp.NotEquals => !actual.Equals(Value, cmp),
                RuleOp.StartsWith => actual.StartsWith(Value, cmp),
                RuleOp.EndsWith => actual.EndsWith(Value, cmp),
                RuleOp.Regex => Regex.IsMatch(actual, Value, RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(250)),
                RuleOp.NotRegex => !Regex.IsMatch(actual, Value, RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(250)),
                _ => false
            };
        }
        catch (ArgumentException) { return false; }          // bad regex
        catch (RegexMatchTimeoutException) { return false; }
    }

    public override string ToString() => $"{Field} {Op} \"{Value}\"";
}

public abstract class RuleBase
{
    public string Name { get; set; } = "New rule";
    public bool Enabled { get; set; } = true;
    public bool MatchAll { get; set; } = true;
    public List<RuleCondition> Conditions { get; set; } = new();

    public bool Matches(LinkInfo l)
    {
        if (!Enabled || Conditions.Count == 0) return false;
        return MatchAll ? Conditions.All(c => c.Matches(l)) : Conditions.Any(c => c.Matches(l));
    }

    [JsonIgnore] public string Summary => string.Join(MatchAll ? "  AND  " : "  OR  ", Conditions.Select(c => c.ToString()));
}

public sealed class LinkFilterRule : RuleBase
{
    public FilterMode Mode { get; set; } = FilterMode.Exclude;
}

/// <summary>JDownloader's "Packagizer": sets properties on links that match.</summary>
public sealed class PackagizerRule : RuleBase
{
    public string? SetPackageName { get; set; }
    public string? SetFolder { get; set; }
    public string? SetPassword { get; set; }
    public string? SetComment { get; set; }
    public LinkPriority? SetPriority { get; set; }
    public bool? SetEnabled { get; set; }
    public bool? SetAutoStart { get; set; }
    public bool? SetExtract { get; set; }
    public int? SetMaxConnections { get; set; }

    [JsonIgnore] public string ActionSummary
    {
        get
        {
            var l = new List<string>();
            if (!string.IsNullOrEmpty(SetPackageName)) l.Add($"package={SetPackageName}");
            if (!string.IsNullOrEmpty(SetFolder)) l.Add($"folder={SetFolder}");
            if (SetPriority != null) l.Add($"priority={SetPriority}");
            if (SetEnabled != null) l.Add($"enabled={SetEnabled}");
            if (SetAutoStart != null) l.Add($"autostart={SetAutoStart}");
            if (SetExtract != null) l.Add($"extract={SetExtract}");
            if (!string.IsNullOrEmpty(SetPassword)) l.Add("password");
            if (SetMaxConnections != null) l.Add($"connections={SetMaxConnections}");
            return string.Join(", ", l);
        }
    }
}

// ----------------------------------------------------------------- schedule

public enum ScheduleKind { DownloadWindow, SpeedLimitWindow }

public sealed class ScheduleRule
{
    public string Name { get; set; } = "Schedule";
    public bool Enabled { get; set; } = true;
    public ScheduleKind Kind { get; set; } = ScheduleKind.DownloadWindow;
    /// <summary>Bit n set = DayOfWeek n (Sunday = 0).</summary>
    public int Days { get; set; } = 0b1111111;
    public TimeSpan Start { get; set; } = TimeSpan.FromHours(1);
    public TimeSpan End { get; set; } = TimeSpan.FromHours(7);
    public long SpeedLimitKB { get; set; } = 512;

    public bool DayEnabled(DayOfWeek d) => (Days & (1 << (int)d)) != 0;

    public bool IsActive(DateTime now)
    {
        if (!Enabled || Days == 0) return false;
        var t = now.TimeOfDay;
        if (Start == End) return DayEnabled(now.DayOfWeek);        // whole day
        if (Start < End) return DayEnabled(now.DayOfWeek) && t >= Start && t < End;
        // crosses midnight: evening part belongs to today, morning part to the day before
        if (t >= Start) return DayEnabled(now.DayOfWeek);
        if (t < End) return DayEnabled(now.AddDays(-1).DayOfWeek);
        return false;
    }

    [JsonIgnore] public string Summary
    {
        get
        {
            var names = Enumerable.Range(0, 7).Where(i => (Days & (1 << i)) != 0).Select(i => ((DayOfWeek)i).ToString()[..3]);
            var what = Kind == ScheduleKind.DownloadWindow ? "Downloads allowed" : $"Limit {SpeedLimitKB} KB/s";
            return $"{what}  {Start:hh\\:mm}–{End:hh\\:mm}  ({string.Join(" ", names)})";
        }
    }
}

// ----------------------------------------------------------------- settings

public sealed class AppSettings : ObservableObject
{
    // --- downloads ---
    private string _downloadFolder = "";
    public string DownloadFolder { get => string.IsNullOrWhiteSpace(_downloadFolder) ? (_downloadFolder = AppPaths.DefaultDownloadFolder()) : _downloadFolder; set => Set(ref _downloadFolder, value); }
    private bool _subfolderPerPackage = true;
    public bool SubfolderPerPackage { get => _subfolderPerPackage; set => Set(ref _subfolderPerPackage, value); }
    private int _maxConcurrent = 3;
    public int MaxConcurrentDownloads { get => _maxConcurrent; set => Set(ref _maxConcurrent, Math.Clamp(value, 1, 50)); }
    private int _maxConn = 8;
    public int MaxConnectionsPerDownload { get => _maxConn; set => Set(ref _maxConn, Math.Clamp(value, 1, 32)); }
    private int _maxPerHost;
    /// <summary>0 = unlimited</summary>
    public int MaxDownloadsPerHost { get => _maxPerHost; set => Set(ref _maxPerHost, Math.Max(0, value)); }
    private int _minSegKb = 1024;
    public int MinSegmentSizeKB { get => _minSegKb; set => Set(ref _minSegKb, Math.Clamp(value, 64, 1024 * 1024)); }
    private bool _limitEnabled;
    public bool SpeedLimitEnabled { get => _limitEnabled; set => Set(ref _limitEnabled, value); }
    private long _limitKb = 1024;
    public long SpeedLimitKB { get => _limitKb; set => Set(ref _limitKb, Math.Max(1, value)); }
    private bool _autoConfirm;
    /// <summary>Skip the link grabber and add straight to the download list.</summary>
    public bool AutoConfirmLinks { get => _autoConfirm; set => Set(ref _autoConfirm, value); }
    private bool _autoStart;
    /// <summary>Start downloading as soon as links are confirmed.</summary>
    public bool AutoStartDownloads { get => _autoStart; set => Set(ref _autoStart, value); }
    private bool _startOnLaunch;
    public bool StartDownloadsOnLaunch { get => _startOnLaunch; set => Set(ref _startOnLaunch, value); }
    private FileExistsPolicy _exists = FileExistsPolicy.AutoRename;
    public FileExistsPolicy FileExists { get => _exists; set => Set(ref _exists, value); }
    private int _autoRetry = 3;
    public int AutoRetryCount { get => _autoRetry; set => Set(ref _autoRetry, Math.Clamp(value, 0, 100)); }
    private int _retryDelay = 15;
    public int AutoRetryDelaySeconds { get => _retryDelay; set => Set(ref _retryDelay, Math.Clamp(value, 1, 3600)); }
    private bool _setTime = true;
    public bool SetFileTimeFromServer { get => _setTime; set => Set(ref _setTime, value); }
    private bool _verifyHashes = true;
    public bool VerifyHashes { get => _verifyHashes; set => Set(ref _verifyHashes, value); }
    private bool _deepAnalyse = true;
    public bool DeepAnalyseHtml { get => _deepAnalyse; set => Set(ref _deepAnalyse, value); }
    private AfterQueueAction _after = AfterQueueAction.None;
    public AfterQueueAction AfterQueue { get => _after; set => Set(ref _after, value); }

    // --- network ---
    private ProxyMode _proxyMode = ProxyMode.System;
    public ProxyMode ProxyMode { get => _proxyMode; set => Set(ref _proxyMode, value); }
    private ProxyType _proxyType = ProxyType.Http;
    public ProxyType ProxyType { get => _proxyType; set => Set(ref _proxyType, value); }
    private string _proxyHost = "";
    public string ProxyHost { get => _proxyHost; set => Set(ref _proxyHost, value); }
    private int _proxyPort = 8080;
    public int ProxyPort { get => _proxyPort; set => Set(ref _proxyPort, value); }
    private string _proxyUser = "";
    public string ProxyUser { get => _proxyUser; set => Set(ref _proxyUser, value); }
    public string ProxyPasswordEnc { get; set; } = "";
    [JsonIgnore] public string ProxyPassword { get => Secret.Unprotect(ProxyPasswordEnc); set { ProxyPasswordEnc = Secret.Protect(value); Raise(); } }
    private string _userAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0 Safari/537.36 Fetchly/1.0";
    public string UserAgent { get => _userAgent; set => Set(ref _userAgent, value); }
    private int _connectTimeout = 20;
    public int ConnectTimeoutSeconds { get => _connectTimeout; set => Set(ref _connectTimeout, Math.Clamp(value, 3, 300)); }
    private int _readTimeout = 30;
    public int ReadTimeoutSeconds { get => _readTimeout; set => Set(ref _readTimeout, Math.Clamp(value, 5, 600)); }
    private int _segRetries = 5;
    public int MaxRetriesPerConnection { get => _segRetries; set => Set(ref _segRetries, Math.Clamp(value, 0, 50)); }

    // --- torrents ---
    private int _tPort = 6881;
    /// <summary>0 = random port.</summary>
    public int TorrentListenPort { get => _tPort; set => Set(ref _tPort, Math.Clamp(value, 0, 65535)); }
    private string _tBind = "";
    /// <summary>Local IP address to listen on (empty = all interfaces). Useful to pin torrent traffic to a VPN adapter.</summary>
    public string TorrentBindAddress { get => _tBind; set => Set(ref _tBind, value ?? ""); }
    private bool _tDht = true, _tPex = true, _tLpd = true, _tFwd = true;
    public bool TorrentDht { get => _tDht; set => Set(ref _tDht, value); }
    public bool TorrentPex { get => _tPex; set => Set(ref _tPex, value); }
    public bool TorrentLocalDiscovery { get => _tLpd; set => Set(ref _tLpd, value); }
    public bool TorrentPortForwarding { get => _tFwd; set => Set(ref _tFwd, value); }
    private TorrentEncryptionMode _tEnc = TorrentEncryptionMode.Prefer;
    public TorrentEncryptionMode TorrentEncryption { get => _tEnc; set => Set(ref _tEnc, value); }
    private int _tConn = 200, _tConnPer = 80, _tSlots = 8;
    public int TorrentMaxConnections { get => _tConn; set => Set(ref _tConn, Math.Clamp(value, 10, 5000)); }
    public int TorrentMaxConnectionsPerTorrent { get => _tConnPer; set => Set(ref _tConnPer, Math.Clamp(value, 5, 1000)); }
    public int TorrentUploadSlotsPerTorrent { get => _tSlots; set => Set(ref _tSlots, Math.Clamp(value, 1, 50)); }
    private long _tDown, _tUp;
    /// <summary>0 = no torrent-specific limit (the global speed limit still applies).</summary>
    public long TorrentDownloadLimitKB { get => _tDown; set => Set(ref _tDown, Math.Max(0, value)); }
    public long TorrentUploadLimitKB { get => _tUp; set => Set(ref _tUp, Math.Max(0, value)); }
    private SeedMode _seedMode = SeedMode.RatioOrTime;
    public SeedMode TorrentSeedMode { get => _seedMode; set => Set(ref _seedMode, value); }
    private double _seedRatio = 1.0;
    public double TorrentSeedRatio { get => _seedRatio; set => Set(ref _seedRatio, Math.Clamp(value, 0.0, 1000.0)); }
    private int _seedMinutes = 120;
    public int TorrentSeedMinutes { get => _seedMinutes; set => Set(ref _seedMinutes, Math.Clamp(value, 1, 525600)); }
    private bool _tResume = true, _tRemove;
    /// <summary>Continue seeding unfinished seeding goals when Fetchly starts.</summary>
    public bool TorrentResumeSeeding { get => _tResume; set => Set(ref _tResume, value); }
    /// <summary>Remove the torrent from the list once its seeding goal is reached (files are kept).</summary>
    public bool TorrentRemoveWhenSeeded { get => _tRemove; set => Set(ref _tRemove, value); }
    /// <summary>Extra tracker URLs added to every torrent (public torrents only).</summary>
    public List<string> TorrentExtraTrackers { get; set; } = new();
    /// <summary>Peers to connect to for every torrent, as host:port (private swarms, seedboxes, testing).</summary>
    public List<string> TorrentExtraPeers { get; set; } = new();

    // --- behaviour ---
    private bool _clipboard = true;
    public bool ClipboardMonitor { get => _clipboard; set => Set(ref _clipboard, value); }
    private bool _minTray;
    public bool MinimizeToTray { get => _minTray; set => Set(ref _minTray, value); }
    private bool _closeTray;
    public bool CloseToTray { get => _closeTray; set => Set(ref _closeTray, value); }
    private bool _notify = true;
    public bool ShowNotifications { get => _notify; set => Set(ref _notify, value); }
    private bool _confirmExit = true;
    public bool ConfirmExitWhenActive { get => _confirmExit; set => Set(ref _confirmExit, value); }
    private bool _startWithWindows;
    public bool StartWithWindows { get => _startWithWindows; set => Set(ref _startWithWindows, value); }

    // --- remote ---
    private bool _cnl = true;
    public bool ClickNLoadEnabled { get => _cnl; set => Set(ref _cnl, value); }
    private int _cnlPort = 9666;
    public int ClickNLoadPort { get => _cnlPort; set => Set(ref _cnlPort, value); }
    private bool _api;
    public bool ApiEnabled { get => _api; set => Set(ref _api, value); }
    private int _apiPort = 9667;
    public int ApiPort { get => _apiPort; set => Set(ref _apiPort, value); }
    private string _apiToken = "";
    public string ApiToken { get => string.IsNullOrEmpty(_apiToken) ? (_apiToken = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16)).ToLowerInvariant()) : _apiToken; set => Set(ref _apiToken, value); }
    private bool _watchEnabled;
    public bool WatchFoldersEnabled { get => _watchEnabled; set => Set(ref _watchEnabled, value); }

    // --- extraction ---
    private bool _autoExtract = true;
    public bool AutoExtract { get => _autoExtract; set => Set(ref _autoExtract, value); }
    private bool _deleteArchives;
    public bool ExtractDeleteArchives { get => _deleteArchives; set => Set(ref _deleteArchives, value); }
    private bool _extractSub;
    public bool ExtractToSubfolder { get => _extractSub; set => Set(ref _extractSub, value); }
    public List<string> ExtractPasswords { get; set; } = new();

    // --- appearance / window ---
    private string _theme = "Dark";
    public string Theme { get => _theme; set => Set(ref _theme, value); }
    private string _accent = "#4C8DFF";
    public string AccentColor { get => _accent; set => Set(ref _accent, value); }
    public double WindowWidth { get; set; } = 1280;
    public double WindowHeight { get; set; } = 780;
    public double? WindowLeft { get; set; }
    public double? WindowTop { get; set; }
    public bool WindowMaximized { get; set; }
    public bool DetailsPanelVisible { get; set; } = true;

    // --- stats ---
    public long LifetimeBytes { get; set; }

    // --- rule lists (UI edits them, then calls Touch()) ---
    public List<LinkFilterRule> LinkFilters { get; set; } = new();
    public List<PackagizerRule> Packagizer { get; set; } = new();
    public List<ScheduleRule> Schedules { get; set; } = new();
    public List<string> WatchFolders { get; set; } = new();

    /// <summary>Signals that a list-type setting changed (so it gets saved).</summary>
    public void Touch() => Raise("Lists");

    [JsonIgnore] public long ConfiguredSpeedLimitBytes => SpeedLimitEnabled ? SpeedLimitKB * 1024 : 0;
}

public sealed class SettingsStore : IDisposable
{
    private readonly string _path;
    private readonly Timer _timer;
    private readonly object _gate = new();
    private bool _dirty;
    public AppSettings Settings { get; }

    private static readonly JsonSerializerOptions Opts = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public SettingsStore(string? path = null)
    {
        _path = path ?? AppPaths.File("settings.json");
        Settings = Load(_path);
        _timer = new Timer(_ => Flush(), null, Timeout.Infinite, Timeout.Infinite);
        Settings.PropertyChanged += (_, _) => { lock (_gate) _dirty = true; _timer.Change(800, Timeout.Infinite); };
    }

    private static AppSettings Load(string path)
    {
        try
        {
            var text = AtomicFile.ReadAllTextWithBackup(path);
            if (!string.IsNullOrWhiteSpace(text))
                return JsonSerializer.Deserialize<AppSettings>(text, Opts) ?? new AppSettings();
        }
        catch (Exception ex) { Log.Error("Could not read settings, using defaults", ex); }
        return new AppSettings();
    }

    public void Flush()
    {
        lock (_gate)
        {
            if (!_dirty) return;
            _dirty = false;
            try { AtomicFile.WriteAllText(_path, JsonSerializer.Serialize(Settings, Opts)); }
            catch (Exception ex) { Log.Error("Could not save settings", ex); _dirty = true; }
        }
    }

    public void SaveNow() { lock (_gate) _dirty = true; Flush(); }

    public void Dispose() { _timer.Dispose(); Flush(); }
}
