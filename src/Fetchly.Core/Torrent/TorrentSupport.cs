using System.Net;
using System.Net.Sockets;
using MonoTorrent;
using MonoTorrent.Client;
using MonoTorrent.Connections;

namespace Fetchly.Core;

/// <summary>The seeding goal for one torrent: global settings, optionally overridden per link.</summary>
public readonly record struct SeedGoal(SeedMode Mode, double Ratio, double Minutes)
{
    public override string ToString() => Mode switch
    {
        SeedMode.Never => "do not seed",
        SeedMode.Forever => "seed forever",
        SeedMode.Ratio => $"until ratio {Ratio:0.##}",
        SeedMode.Time => $"for {FormatMinutes(Minutes)}",
        SeedMode.RatioOrTime => $"until ratio {Ratio:0.##} or {FormatMinutes(Minutes)}",
        _ => $"until ratio {Ratio:0.##} and {FormatMinutes(Minutes)}"
    };

    private static string FormatMinutes(double m) => m >= 120 ? $"{m / 60:0.#} h" : $"{m:0.#} min";
}

public static class TorrentSeedPolicy
{
    public static SeedGoal Resolve(AppSettings s, DownloadItem item)
        => new(item.SeedModeOverride ?? s.TorrentSeedMode, item.SeedRatioOverride ?? s.TorrentSeedRatio, item.SeedMinutesOverride ?? s.TorrentSeedMinutes);

    /// <summary>True when seeding may stop. <paramref name="ratio"/> = uploaded / torrent size, <paramref name="seconds"/> = time spent seeding.</summary>
    public static bool IsReached(SeedGoal g, double ratio, double seconds)
    {
        bool byRatio = ratio >= g.Ratio, byTime = seconds >= g.Minutes * 60.0;
        return g.Mode switch
        {
            SeedMode.Never => true,
            SeedMode.Forever => false,
            SeedMode.Ratio => byRatio,
            SeedMode.Time => byTime,
            SeedMode.RatioOrTime => byRatio || byTime,
            SeedMode.RatioAndTime => byRatio && byTime,
            _ => true
        };
    }
}

public sealed record TorrentFileEntry(int Index, string Path, long Length);

/// <summary>Helpers for magnet links and .torrent files.</summary>
public static class TorrentLinks
{
    public static string TorrentsDir => Directory.CreateDirectory(AppPaths.File("torrents")).FullName;

    public static bool IsMagnet(string? url) => url != null && url.TrimStart().StartsWith("magnet:", StringComparison.OrdinalIgnoreCase);

    public static bool TryParseMagnet(string? url, out MagnetLink magnet)
    {
        magnet = null!;
        if (!IsMagnet(url)) return false;
        try { return MagnetLink.TryParse(url!.Trim(), out magnet!) && magnet != null; }
        catch { return false; }
    }

    public static string HashKey(InfoHashes h) => h.V1OrV2.ToHex().ToLowerInvariant();

    public static string MagnetFor(InfoHashes hashes, string? name)
    {
        var s = "magnet:?xt=urn:btih:" + HashKey(hashes);
        if (!string.IsNullOrWhiteSpace(name)) s += "&dn=" + Uri.EscapeDataString(name);
        return s;
    }

    public static bool LooksLikeTorrentUrl(Uri uri, string? contentType)
        => uri.AbsolutePath.EndsWith(".torrent", StringComparison.OrdinalIgnoreCase)
           || (contentType?.Contains("bittorrent", StringComparison.OrdinalIgnoreCase) ?? false);

    /// <summary>Downloads and validates a .torrent file (max 16 MB).</summary>
    public static async Task<(Torrent torrent, byte[] bytes)> FetchAsync(HttpClient client, Uri uri, RequestContext rc, TimeSpan timeout, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        using var req = new HttpRequestMessage(HttpMethod.Get, uri);
        rc.Apply(req);
        try
        {
            using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                int code = (int)resp.StatusCode;
                if (code is 404 or 410) throw new FatalJobException($"HTTP {code} – torrent file not found", null, true);
                var hse = new HttpStatusException(resp.StatusCode);
                if (!hse.IsTransient && code < 500) throw new FatalJobException(hse.Message, hse);
                throw hse;
            }
            if (resp.Content.Headers.ContentLength is > 16 * 1024 * 1024) throw new FatalJobException("Torrent file is too large");
            using var ms = new MemoryStream();
            await using var stream = await resp.Content.ReadAsStreamAsync(cts.Token).ConfigureAwait(false);
            var buf = new byte[64 * 1024];
            int n;
            while ((n = await stream.ReadAsync(buf, cts.Token).ConfigureAwait(false)) > 0)
            {
                ms.Write(buf, 0, n);
                if (ms.Length > 16 * 1024 * 1024) throw new FatalJobException("Torrent file is too large");
            }
            var bytes = ms.ToArray();
            if (!Torrent.TryLoad(bytes, out var torrent) || torrent == null) throw new FatalJobException("The link did not return a valid .torrent file");
            return (torrent, bytes);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new TimeoutException("Connection timed out"); }
    }

    /// <summary>Stores a copy of the metadata so the torrent can be resumed without its original source.</summary>
    public static string SaveCopy(byte[] bytes, Torrent torrent)
    {
        var path = Path.Combine(TorrentsDir, HashKey(torrent.InfoHashes) + ".torrent");
        File.WriteAllBytes(path, bytes);
        return path;
    }

    public static bool TryLoadFile(string path, out Torrent torrent, out byte[] bytes)
    {
        torrent = null!; bytes = Array.Empty<byte>();
        try
        {
            var fi = new FileInfo(path);
            if (!fi.Exists || fi.Length > 16 * 1024 * 1024) return false;
            bytes = File.ReadAllBytes(path);
            return Torrent.TryLoad(bytes, out torrent!) && torrent != null;
        }
        catch { return false; }
    }

    public static async Task<List<TorrentFileEntry>> ListFilesAsync(string torrentPath)
    {
        var t = await Torrent.LoadAsync(torrentPath).ConfigureAwait(false);
        return t.Files.Select((f, i) => new TorrentFileEntry(i, f.Path, f.Length)).ToList();
    }
}

/// <summary>
/// Owns the shared BitTorrent engine (listening port, DHT, rate limits). The engine is created lazily when the first
/// torrent starts, so users who never use torrents never open a listening port.
/// </summary>
public sealed class TorrentService : IDisposable
{
    private readonly AppSettings _s;
    private readonly Func<long> _globalDownloadBytes;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private ClientEngine? _engine;
    private string _signature = "";
    private int _lastDown = -1, _lastUp = -1;
    private bool _disposed;

    /// <summary>Peers to connect to in addition to trackers/DHT (used by tests; also handy for private setups).</summary>
    public List<Uri> ExtraPeers { get; } = new();
    public string Status { get; private set; } = "Idle (starts with the first torrent)";
    public int ActiveCount => _engine?.Torrents.Count ?? 0;

    public TorrentService(AppSettings settings, Func<long>? globalDownloadBytesPerSecond = null)
    {
        _s = settings;
        _globalDownloadBytes = globalDownloadBytesPerSecond ?? (() => 0);
    }

    private static string CacheDir => Directory.CreateDirectory(AppPaths.File("torrent-cache")).FullName;

    private string Signature() => string.Join("|", _s.TorrentListenPort, _s.TorrentBindAddress, _s.TorrentDht, _s.TorrentLocalDiscovery,
        _s.TorrentPortForwarding, _s.TorrentEncryption, _s.TorrentMaxConnections);

    private (int down, int up) Rates()
    {
        long global = _globalDownloadBytes();
        long own = _s.TorrentDownloadLimitKB * 1024;
        long down = global > 0 && own > 0 ? Math.Min(global, own) : Math.Max(global, own);
        long up = _s.TorrentUploadLimitKB * 1024;
        return ((int)Math.Min(down, int.MaxValue), (int)Math.Min(up, int.MaxValue));
    }

    public async Task<ClientEngine> GetEngineAsync()
    {
        await _lock.WaitAsync().ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var sig = Signature();
            if (_engine != null && sig != _signature)
            {
                if (_engine.Torrents.Count == 0) await StopEngine().ConfigureAwait(false);
                else Status = "Network settings changed – applied once all torrents are stopped";
            }
            _engine ??= CreateEngine(sig);
            return _engine;
        }
        finally { _lock.Release(); }
    }

    private ClientEngine CreateEngine(string sig)
    {
        IPAddress bind = IPAddress.Any;
        if (!string.IsNullOrWhiteSpace(_s.TorrentBindAddress) && IPAddress.TryParse(_s.TorrentBindAddress.Trim(), out var parsed)) bind = parsed;
        int port = _s.TorrentListenPort;
        var (down, up) = Rates();
        var enc = _s.TorrentEncryption switch
        {
            TorrentEncryptionMode.Require => new List<EncryptionType> { EncryptionType.RC4Header, EncryptionType.RC4Full },
            TorrentEncryptionMode.Disable => new List<EncryptionType> { EncryptionType.PlainText },
            _ => new List<EncryptionType> { EncryptionType.RC4Header, EncryptionType.RC4Full, EncryptionType.PlainText }
        };
        var listen = new Dictionary<string, IPEndPoint>();
        if (bind.AddressFamily == AddressFamily.InterNetworkV6) listen["ipv6"] = new IPEndPoint(bind, port);
        else
        {
            listen["ipv4"] = new IPEndPoint(bind, port);
            if (bind.Equals(IPAddress.Any) && Socket.OSSupportsIPv6) listen["ipv6"] = new IPEndPoint(IPAddress.IPv6Any, port);
        }
        var b = new EngineSettingsBuilder
        {
            CacheDirectory = CacheDir,
            AutoSaveLoadFastResume = true,
            AutoSaveLoadMagnetLinkMetadata = true,
            AutoSaveLoadDhtCache = _s.TorrentDht,
            AllowPortForwarding = _s.TorrentPortForwarding && bind.Equals(IPAddress.Any),
            AllowLocalPeerDiscovery = _s.TorrentLocalDiscovery,
            DhtEndPoint = _s.TorrentDht && bind.AddressFamily == AddressFamily.InterNetwork ? new IPEndPoint(bind, port) : null,
            MaximumConnections = _s.TorrentMaxConnections,
            MaximumDownloadRate = down,
            MaximumUploadRate = up,
            AllowedEncryption = enc,
            ListenEndPoints = listen
        };
        var engine = new ClientEngine(b.ToSettings());
        _signature = sig;
        _lastDown = down; _lastUp = up;
        Status = $"Engine running ({(port == 0 ? "random port" : "port " + port)}{(_s.TorrentDht ? ", DHT" : "")})";
        Log.Info("BitTorrent engine started: " + Status);
        return engine;
    }

    /// <summary>Applies changed speed limits to the running engine (cheap when nothing changed).</summary>
    public async Task RefreshRatesAsync()
    {
        var e = _engine;
        if (e == null || _disposed) return;
        var (down, up) = Rates();
        if (down == _lastDown && up == _lastUp) return;
        _lastDown = down; _lastUp = up;
        try
        {
            var nb = new EngineSettingsBuilder(e.Settings) { MaximumDownloadRate = down, MaximumUploadRate = up };
            await e.UpdateSettingsAsync(nb.ToSettings()).ConfigureAwait(false);
        }
        catch (Exception ex) { Log.Warn("Could not update torrent rate limits: " + ex.Message); }
    }

    public TorrentSettings MakeTorrentSettings() => new TorrentSettingsBuilder
    {
        AllowDht = _s.TorrentDht,
        AllowPeerExchange = _s.TorrentPex,
        MaximumConnections = _s.TorrentMaxConnectionsPerTorrent,
        UploadSlots = _s.TorrentUploadSlotsPerTorrent
    }.ToSettings();

    private async Task StopEngine()
    {
        var e = _engine;
        _engine = null;
        if (e == null) return;
        try { await e.StopAllAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); } catch { }
        try { e.Dispose(); } catch { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { StopEngine().GetAwaiter().GetResult(); } catch { }
    }
}
