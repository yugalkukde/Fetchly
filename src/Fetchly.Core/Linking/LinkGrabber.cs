using System.Net;
using MonoTorrent;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;

namespace Fetchly.Core;

public sealed class AddLinksRequest
{
    public string Text { get; set; } = "";
    public List<string> Urls { get; set; } = new();
    public string? PackageName { get; set; }
    public string? Folder { get; set; }
    public LinkPriority Priority { get; set; } = LinkPriority.Normal;
    public bool AutoConfirm { get; set; }
    public bool AutoStart { get; set; }
    public bool ForceStart { get; set; }
    public bool? Extract { get; set; }
    public string? Password { get; set; }
    public bool DeepAnalyse { get; set; } = true;
    public string? Referer { get; set; }
    public string? Cookies { get; set; }
    public string? Comment { get; set; }
    public bool Enabled { get; set; } = true;
    public string? Source { get; set; }
    /// <summary>Local .torrent files to add.</summary>
    public List<string> TorrentFiles { get; set; } = new();
}

public sealed record AddResult(int Added, int Duplicates, int Filtered, int Offline, int EmptyPages)
{
    public override string ToString()
    {
        var parts = new List<string> { $"{Added} link(s) added" };
        if (Duplicates > 0) parts.Add($"{Duplicates} duplicate(s) skipped");
        if (Filtered > 0) parts.Add($"{Filtered} filtered out");
        if (Offline > 0) parts.Add($"{Offline} offline");
        return string.Join(", ", parts);
    }
}

/// <summary>
/// JDownloader's "LinkGrabber": collects links, checks their availability/size, groups them into
/// packages, applies filters and packagizer rules, then hands confirmed links to the download manager.
/// </summary>
public sealed class LinkGrabber
{
    private readonly AppSettings _s;
    private readonly HttpClientProvider _http;
    private readonly DownloadManager _dm;
    private readonly AccountManager _accounts;
    private readonly object _gate = new();
    private int _busy;
    private CancellationTokenSource _cts = new();

    public PackageList List { get; } = new();
    public event Action<AddResult>? BatchCompleted;
    public event Action<bool>? BusyChanged;
    public bool IsBusy => Volatile.Read(ref _busy) > 0;

    public LinkGrabber(AppSettings settings, HttpClientProvider http, DownloadManager dm, AccountManager accounts)
    {
        _s = settings; _http = http; _dm = dm; _accounts = accounts;
    }

    public void CancelAll()
    {
        var old = Interlocked.Exchange(ref _cts, new CancellationTokenSource());
        try { old.Cancel(); } catch { }
        foreach (var i in List.SnapshotItems()) if (i.Availability == Availability.Checking) i.Availability = Availability.Unknown;
    }

    // ------------------------------------------------------------------ adding

    private sealed class Batch
    {
        public required AddLinksRequest Req;
        public HashSet<string> Known = new(StringComparer.Ordinal);
        public List<DownloadItem> Added = new();
        public HashSet<DownloadItem> AutoStartItems = new();
        public int Duplicates, Filtered, Offline, EmptyPages;
        public CancellationToken Ct;
        public SemaphoreSlim Gate = new(8);
        public readonly object Lock = new();
    }

    public async Task<AddResult> AddAsync(AddLinksRequest req, CancellationToken ct = default)
    {
        var urls = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var u in req.Urls.Concat(LinkParser.ExtractUrls(req.Text)))
        {
            var n = LinkParser.Normalize(u, out _, out _);
            if (n != null && seen.Add(n)) urls.Add(u);
        }
        if (urls.Count == 0 && req.TorrentFiles.Count == 0) return new AddResult(0, 0, 0, 0, 0);

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _cts.Token);
        var batch = new Batch { Req = req, Ct = linked.Token };
        foreach (var i in List.SnapshotItems().Concat(_dm.List.SnapshotItems()))
        {
            batch.Known.Add(i.Url);
            if (!string.IsNullOrEmpty(i.InfoHash)) batch.Known.Add("btih:" + i.InfoHash);
        }

        if (Interlocked.Increment(ref _busy) == 1) BusyChanged?.Invoke(true);
        try
        {
            foreach (var f in req.TorrentFiles) AddTorrentFile(batch, f);
            var tasks = urls.Select(u => ProcessUrl(batch, u, null, 0)).ToArray();
            await Task.WhenAll(tasks).ConfigureAwait(false);
        }
        finally
        {
            if (Interlocked.Decrement(ref _busy) == 0) BusyChanged?.Invoke(false);
        }

        var result = new AddResult(batch.Added.Count, batch.Duplicates, batch.Filtered, batch.Offline, batch.EmptyPages);
        if (batch.Added.Count > 0)
        {
            if (req.AutoConfirm || _s.AutoConfirmLinks)
            {
                bool start = req.AutoStart || req.ForceStart || _s.AutoStartDownloads;
                ConfirmItems(batch.Added.Where(i => i.Availability != Availability.Offline), start, req.ForceStart);
            }
            else if (batch.AutoStartItems.Count > 0)
            {
                ConfirmItems(batch.AutoStartItems.Where(i => i.Availability != Availability.Offline), true);
            }
        }
        BatchCompleted?.Invoke(result);
        return result;
    }

    private static bool SameHost(string a, string? b)
        => b == null || (Uri.TryCreate(a, UriKind.Absolute, out var ua) && Uri.TryCreate(b, UriKind.Absolute, out var ub) && string.Equals(ua.Host, ub.Host, StringComparison.OrdinalIgnoreCase));

    private RequestContext MakeContext(Batch b, string url, string? user, string? pass, string? referer, string? sourcePage)
    {
        // cookies the user typed belong to the page they were copied from – never send them to third-party hosts found on it
        var rc = new RequestContext { UserAgent = _s.UserAgent, Referer = referer ?? b.Req.Referer, Cookie = SameHost(url, sourcePage) ? b.Req.Cookies : null, User = user, Password = pass };
        if (rc.User == null && Uri.TryCreate(url, UriKind.Absolute, out var u))
        {
            var acc = _accounts.Find(u.Host);
            if (acc != null) { rc.User = acc.Username; rc.Password = acc.Password; }
        }
        return rc;
    }

    private void AddTorrentFile(Batch b, string path)
    {
        try
        {
            if (!TorrentLinks.TryLoadFile(path, out var tor, out var bytes))
            {
                Log.Warn("Not a valid .torrent file: " + path);
                lock (b.Lock) b.Offline++;
                return;
            }
            var hash = TorrentLinks.HashKey(tor.InfoHashes);
            if (IsKnown(b, "btih:" + hash)) return;
            var item = new DownloadItem
            {
                Url = TorrentLinks.MagnetFor(tor.InfoHashes, tor.Name), Kind = DownloadKind.Torrent, InfoHash = hash,
                TorrentFilePath = TorrentLinks.SaveCopy(bytes, tor), FileName = FileNameUtil.Sanitize(tor.Name, hash), TotalSize = tor.Size,
                Availability = Availability.Online, Priority = b.Req.Priority, Enabled = b.Req.Enabled, Comment = b.Req.Comment, State = DownloadState.Queued
            };
            AddResolvedItem(b, item, null);
        }
        catch (Exception ex) { Log.Warn("Could not add torrent " + path + ": " + ex.Message); }
    }

    private bool IsKnown(Batch b, string url)
    {
        lock (b.Lock)
        {
            if (b.Known.Contains(url)) { b.Duplicates++; return true; }
            b.Known.Add(url);
            return false;
        }
    }

    private async Task ProcessUrl(Batch b, string rawUrl, string? sourcePage, int depth, string? pageTitle = null)
    {
        var url = LinkParser.Normalize(rawUrl, out var user, out var pass);
        if (url == null) return;
        MagnetLink? magnet = null;
        if (TorrentLinks.IsMagnet(url) && !TorrentLinks.TryParseMagnet(url, out magnet)) return;
        if (IsKnown(b, magnet != null ? "btih:" + TorrentLinks.HashKey(magnet.InfoHashes) : url)) return;
        await b.Gate.WaitAsync(b.Ct).ConfigureAwait(false);
        List<string>? children = null;
        string? title = null;
        try
        {
            b.Ct.ThrowIfCancellationRequested();
            var uri = magnet != null ? new Uri("http://magnet.invalid/") : new Uri(url);
            var item = new DownloadItem
            {
                Url = url, SourceUrl = sourcePage, Referer = b.Req.Referer ?? sourcePage, Cookies = SameHost(url, sourcePage) ? b.Req.Cookies : null,
                Priority = b.Req.Priority, Enabled = b.Req.Enabled, Comment = b.Req.Comment,
                Availability = Availability.Checking, State = DownloadState.Queued
            };
            if (user != null) item.SetAuth(user, pass);

            if (magnet != null)
            {
                item.Kind = DownloadKind.Torrent;
                item.InfoHash = TorrentLinks.HashKey(magnet.InfoHashes);
                item.FileName = FileNameUtil.Sanitize(magnet.Name, item.InfoHash);
                if (magnet.Size is { } sz) item.TotalSize = sz;
                item.Availability = Availability.Unknown;
            }
            else if (uri.Scheme is "ftp" or "ftps")
            {
                item.Kind = DownloadKind.Ftp;
                item.FileName = FileNameUtil.FromUri(uri);
                item.Availability = Availability.Unknown;
            }
            else
            {
                var rc = MakeContext(b, url, user, pass, item.Referer, sourcePage);
                var probe = await HttpProber.ProbeAsync(_http.Web, uri, rc, TimeSpan.FromSeconds(_s.ConnectTimeoutSeconds + _s.ReadTimeoutSeconds), b.Ct).ConfigureAwait(false);
                if (probe.Ok)
                {
                    item.ContentType = probe.ContentType;
                    item.ResumeSupported = probe.AcceptsRanges;
                    if (!probe.IsHtml && TorrentLinks.LooksLikeTorrentUrl(probe.FinalUri ?? uri, probe.ContentType))
                    {
                        var timeout = TimeSpan.FromSeconds(_s.ConnectTimeoutSeconds + _s.ReadTimeoutSeconds);
                        try
                        {
                            var (tor, bytes) = await TorrentLinks.FetchAsync(_http.Web, uri, rc, timeout, b.Ct).ConfigureAwait(false);
                            if (IsKnown(b, "btih:" + TorrentLinks.HashKey(tor.InfoHashes))) return;
                            item.Kind = DownloadKind.Torrent;
                            item.InfoHash = TorrentLinks.HashKey(tor.InfoHashes);
                            item.TorrentFilePath = TorrentLinks.SaveCopy(bytes, tor);
                            item.FileName = FileNameUtil.Sanitize(tor.Name, item.InfoHash);
                            item.TotalSize = tor.Size;
                            item.Availability = Availability.Online;
                        }
                        catch (FatalJobException ex)
                        {
                            item.Kind = DownloadKind.Torrent;
                            item.FileName = FileNameUtil.FromUri(uri);
                            item.Availability = ex.Offline ? Availability.Offline : Availability.Error;
                            item.Error = ex.Message;
                            if (ex.Offline) { item.State = DownloadState.Offline; lock (b.Lock) b.Offline++; }
                        }
                    }
                    else if (probe.IsHls)
                    {
                        item.Kind = DownloadKind.Hls;
                        item.FileName = Path.GetFileNameWithoutExtension(probe.FileName ?? FileNameUtil.FromUri(uri)) + ".ts";
                        item.Availability = Availability.Online;
                    }
                    else if (probe.IsHtml && depth == 0 && b.Req.DeepAnalyse && _s.DeepAnalyseHtml)
                    {
                        var (links, t) = await CrawlPage(b, uri, rc).ConfigureAwait(false);
                        if (links.Count > 0) { children = links; title = t; }
                        else { lock (b.Lock) b.EmptyPages++; }
                        item.FileName = probe.FileName;
                        item.TotalSize = probe.Length;
                        item.Availability = Availability.Online;
                    }
                    else if (probe.IsHtml && depth > 0)
                    {
                        return;                     // linked pages are not files
                    }
                    else
                    {
                        item.FileName = probe.FileName;
                        item.TotalSize = probe.Length;
                        item.Availability = Availability.Online;
                    }
                    var ds = (probe.FinalUri ?? uri);
                    if (string.IsNullOrWhiteSpace(item.FileName)) item.FileName = FileNameUtil.FromUri(ds);
                    item.FileName = FileNameUtil.Sanitize(item.FileName);
                }
                else
                {
                    item.FileName = FileNameUtil.FromUri(uri);
                    if (probe.Gone) { item.Availability = Availability.Offline; item.State = DownloadState.Offline; item.Error = probe.Error; lock (b.Lock) b.Offline++; }
                    else { item.Availability = Availability.Error; item.Error = probe.Error; }
                }
            }

            if (children == null) AddResolvedItem(b, item, pageTitle);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Log.Warn($"Link check failed for {url}: {ex.Message}"); }
        finally { b.Gate.Release(); }

        if (children != null && !b.Ct.IsCancellationRequested)
        {
            var tasks = children.Select(c => ProcessUrl(b, c, url, depth + 1, title)).ToArray();
            await Task.WhenAll(tasks).ConfigureAwait(false);
        }
    }

    // ------------------------------------------------------------------ html crawling

    private static readonly Regex AttrLinkRx = new(@"<(?<tag>a|source|video|audio|embed|link|track)\b[^>]*?\b(?<attr>href|src|data-src|data-url|data-href)\s*=\s*(?:""(?<v>[^""]*)""|'(?<v>[^']*)'|(?<v>[^\s>]+))", RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.Singleline);
    private static readonly Regex MetaRx = new(@"<meta\b[^>]*?\b(?:property|name)\s*=\s*[""'](?:og:video(?::url|:secure_url)?|og:audio(?::url)?)[""'][^>]*?content\s*=\s*[""'](?<v>[^""']+)[""']", RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.Singleline);
    private static readonly Regex RawMediaRx = new(@"https?://[^\s""'<>\\]+?\.(?:m3u8|mp4|webm|mkv|mp3|m4a|flac)(?:\?[^\s""'<>\\]*)?", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex TitleRx = new(@"<title[^>]*>(?<t>.*?)</title>", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);

    private async Task<(List<string> links, string? title)> CrawlPage(Batch b, Uri page, RequestContext rc)
    {
        string html;
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(b.Ct);
            cts.CancelAfter(TimeSpan.FromSeconds(_s.ConnectTimeoutSeconds + _s.ReadTimeoutSeconds));
            using var req = new HttpRequestMessage(HttpMethod.Get, page);
            rc.Apply(req);
            using var resp = await _http.Web.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return (new List<string>(), null);
            using var stream = await resp.Content.ReadAsStreamAsync(cts.Token).ConfigureAwait(false);
            var ms = new MemoryStream();
            var buf = new byte[64 * 1024];
            int n;
            while ((n = await stream.ReadAsync(buf, cts.Token).ConfigureAwait(false)) > 0)
            {
                ms.Write(buf, 0, n);
                if (ms.Length > 6 * 1024 * 1024) break;      // pages bigger than 6 MB: look at what we have
            }
            var enc = System.Text.Encoding.UTF8;
            var cs = resp.Content.Headers.ContentType?.CharSet;
            if (!string.IsNullOrWhiteSpace(cs)) { try { enc = System.Text.Encoding.GetEncoding(cs.Trim('"')); } catch { } }
            html = enc.GetString(ms.ToArray());
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            Log.Debug($"Page crawl failed for {page}: {ex.Message}");
            return (new List<string>(), null);
        }

        return (ExtractLinksFromHtml(html, page), ExtractTitle(html));
    }

    public static string? ExtractTitle(string html)
    {
        var m = TitleRx.Match(html);
        if (!m.Success) return null;
        var t = WebUtility.HtmlDecode(Regex.Replace(m.Groups["t"].Value, @"\s+", " ")).Trim();
        return t.Length == 0 ? null : (t.Length > 100 ? t[..100] : t);
    }

    public static List<string> ExtractLinksFromHtml(string html, Uri baseUri)
    {
        var found = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { baseUri.AbsoluteUri };
        // honour <base href>
        var bm = Regex.Match(html, @"<base\b[^>]*?\bhref\s*=\s*[""']([^""']+)[""']", RegexOptions.IgnoreCase);
        if (bm.Success && Uri.TryCreate(baseUri, WebUtility.HtmlDecode(bm.Groups[1].Value), out var nb)) baseUri = nb;

        void Consider(string? raw, bool alwaysMedia)
        {
            if (string.IsNullOrWhiteSpace(raw) || found.Count >= 2000) return;
            raw = WebUtility.HtmlDecode(raw.Trim());
            if (raw.StartsWith('#') || raw.StartsWith("javascript:", StringComparison.OrdinalIgnoreCase) || raw.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase)
                || raw.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) return;
            if (!Uri.TryCreate(baseUri, raw, out var abs)) return;
            if (abs.Scheme == "magnet")
            {
                if (TorrentLinks.TryParseMagnet(raw, out _) && seen.Add(raw)) found.Add(raw);
                return;
            }
            if (abs.Scheme is not ("http" or "https" or "ftp" or "ftps")) return;
            var path = abs.AbsolutePath;
            bool interesting = alwaysMedia || FileNameUtil.HasKnownFileExtension(path) || path.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase);
            if (!interesting) return;
            var norm = abs.GetLeftPart(UriPartial.Query);
            if (seen.Add(norm)) found.Add(norm);
        }

        foreach (Match m in AttrLinkRx.Matches(html))
        {
            var tag = m.Groups["tag"].Value.ToLowerInvariant();
            var attr = m.Groups["attr"].Value.ToLowerInvariant();
            bool media = tag is "source" or "video" or "audio" or "track" && attr is "src" or "data-src";
            if (tag == "link" && !m.Value.Contains("enclosure", StringComparison.OrdinalIgnoreCase)) continue;
            Consider(m.Groups["v"].Value, media);
        }
        foreach (Match m in MetaRx.Matches(html)) Consider(m.Groups["v"].Value, true);
        foreach (Match m in RawMediaRx.Matches(html)) Consider(m.Value.Replace("\\/", "/"), true);
        return found;
    }

    // ------------------------------------------------------------------ packaging, filters, packagizer

    private static string Expand(string template, LinkInfo info, string packageName)
    {
        return template
            .Replace("{host}", FileNameUtil.SanitizeFolderName(info.Host, "host"), StringComparison.OrdinalIgnoreCase)
            .Replace("{date}", DateTime.Now.ToString("yyyy-MM-dd"), StringComparison.OrdinalIgnoreCase)
            .Replace("{category}", info.Category.ToString(), StringComparison.OrdinalIgnoreCase)
            .Replace("{ext}", info.Extension, StringComparison.OrdinalIgnoreCase)
            .Replace("{package}", FileNameUtil.SanitizeFolderName(packageName), StringComparison.OrdinalIgnoreCase);
    }

    private void AddResolvedItem(Batch b, DownloadItem item, string? pageTitle)
    {
        var req = b.Req;
        var info = new LinkInfo(item.Url, item.Host, item.DisplayName, item.TotalSize, item.Availability, item.SourceUrl);

        // ---- link filters ----
        var filters = _s.LinkFilters.Where(f => f.Enabled).ToList();
        if (filters.Any(f => f.Mode == FilterMode.Exclude && f.Matches(info)))
        { lock (b.Lock) b.Filtered++; return; }
        var whitelist = filters.Where(f => f.Mode == FilterMode.IncludeOnly).ToList();
        if (whitelist.Count > 0 && !whitelist.Any(f => f.Matches(info)))
        { lock (b.Lock) b.Filtered++; return; }

        // ---- packagizer ----
        string? setPackage = null, setFolder = null, setPassword = null, setComment = null;
        bool? setAutoStart = null, setExtract = null;
        foreach (var r in _s.Packagizer)
        {
            if (!r.Matches(info)) continue;
            if (!string.IsNullOrEmpty(r.SetPackageName)) setPackage = r.SetPackageName;
            if (!string.IsNullOrEmpty(r.SetFolder)) setFolder = r.SetFolder;
            if (!string.IsNullOrEmpty(r.SetPassword)) setPassword = r.SetPassword;
            if (!string.IsNullOrEmpty(r.SetComment)) setComment = r.SetComment;
            if (r.SetPriority != null) item.Priority = r.SetPriority.Value;
            if (r.SetEnabled != null) item.Enabled = r.SetEnabled.Value;
            if (r.SetAutoStart != null) setAutoStart = r.SetAutoStart;
            if (r.SetExtract != null) setExtract = r.SetExtract;
            if (r.SetMaxConnections is > 0) item.MaxConnections = r.SetMaxConnections.Value;
        }
        if (setComment != null) item.Comment = setComment;

        // ---- package ----
        string key, name;
        if (!string.IsNullOrWhiteSpace(setPackage)) { name = Expand(setPackage, info, ArchiveNaming.PackageName(info.FileName)); key = "name:" + name; }
        else if (!string.IsNullOrWhiteSpace(req.PackageName)) { name = req.PackageName!.Trim(); key = "name:" + name; }
        else if (item.Kind == DownloadKind.Torrent) { name = item.FileName ?? "Torrent"; key = "btih:" + item.InfoHash; }
        else if (item.SourceUrl != null) { name = pageTitle ?? (Uri.TryCreate(item.SourceUrl, UriKind.Absolute, out var su) ? su.Host : "Links"); key = "page:" + item.SourceUrl; }
        else { name = ArchiveNaming.PackageName(info.FileName); key = "grp:" + ArchiveNaming.GroupKey(info.FileName); }
        name = name.Trim();
        if (name.Length == 0) name = "Package";

        string folder;
        if (!string.IsNullOrWhiteSpace(setFolder)) folder = Expand(setFolder, info, name);
        else if (!string.IsNullOrWhiteSpace(req.Folder)) folder = req.Folder!;
        else if (item.Kind == DownloadKind.Torrent) folder = _s.DownloadFolder;       // multi-file torrents create their own folder
        else folder = _s.SubfolderPerPackage ? Path.Combine(_s.DownloadFolder, FileNameUtil.SanitizeFolderName(name)) : _s.DownloadFolder;

        lock (List.SyncRoot)
        {
            var pkg = List.Packages.FirstOrDefault(p => p.AutoKey == key && string.Equals(p.Folder, folder, StringComparison.OrdinalIgnoreCase));
            if (pkg == null)
            {
                pkg = new DownloadPackage
                {
                    Name = name, AutoKey = key, Folder = folder, Comment = req.Comment,
                    ExtractAfter = setExtract ?? req.Extract ?? _s.AutoExtract
                };
                var pw = setPassword ?? req.Password;
                if (!string.IsNullOrWhiteSpace(pw))
                    pkg.Passwords.AddRange(pw.Split(new[] { '\n', ';' }, StringSplitOptions.RemoveEmptyEntries).Select(p => p.Trim()).Where(p => p.Length > 0));
                List.AddItem(pkg, item);
            }
            else List.AddItem(pkg, item);
        }
        lock (b.Lock)
        {
            b.Added.Add(item);
            if (setAutoStart == true) b.AutoStartItems.Add(item);
        }
    }

    // ------------------------------------------------------------------ confirm / maintenance

    /// <summary>Moves links from the grabber into the download list (JDownloader: "Add to downloads").</summary>
    public int ConfirmItems(IEnumerable<DownloadItem> items, bool start, bool force = false)
    {
        var chosen = items.Where(i => i.Package != null).ToList();
        if (chosen.Count == 0) return 0;
        var byPackage = chosen.GroupBy(i => i.Package!).ToList();
        foreach (var g in byPackage)
        {
            var src = g.Key;
            var group = g.ToList();
            // reset checking state
            foreach (var i in group)
            {
                if (i.Availability == Availability.Checking) i.Availability = Availability.Unknown;
                if (i.State == DownloadState.Offline) { i.State = DownloadState.Queued; }
            }
            lock (_dm.List.SyncRoot)
            {
                var target = _dm.List.Packages.FirstOrDefault(p => p.AutoKey != null && p.AutoKey == src.AutoKey
                                                                   && string.Equals(p.Folder, src.Folder, StringComparison.OrdinalIgnoreCase));
                if (target == null)
                {
                    target = new DownloadPackage
                    {
                        Name = src.Name, Folder = src.Folder, AutoKey = src.AutoKey, Comment = src.Comment,
                        ExtractAfter = src.ExtractAfter, Passwords = new List<string>(src.Passwords)
                    };
                }
                else
                {
                    foreach (var pw in src.Passwords) if (!target.Passwords.Contains(pw)) target.Passwords.Add(pw);
                    if (src.ExtractAfter) target.ExtractAfter = true;
                    target.Extracted = false;       // new parts arrived
                }
                List.RemoveItems(group);
                _dm.List.AddItems(target, group);
            }
        }
        if (force) _dm.ForceStart(chosen);
        else if (start) _dm.StartItems(chosen.Where(i => i.Enabled));
        return chosen.Count;
    }

    public void RemoveItems(IEnumerable<DownloadItem> items) => List.RemoveItems(items);

    public void RemoveOffline()
    {
        List.RemoveItems(List.SnapshotItems().Where(i => i.Availability == Availability.Offline).ToList());
    }

    public void Clear() { CancelAll(); List.Clear(); }

    /// <summary>Re-probes links (size/name/online state).</summary>
    public async Task RecheckAsync(IEnumerable<DownloadItem> items, CancellationToken ct = default)
    {
        var list = items.Where(i => Uri.TryCreate(i.Url, UriKind.Absolute, out var u) && u.Scheme is "http" or "https").ToList();
        foreach (var i in list) i.Availability = Availability.Checking;
        if (Interlocked.Increment(ref _busy) == 1) BusyChanged?.Invoke(true);
        try
        {
            using var gate = new SemaphoreSlim(8);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _cts.Token);
            await Task.WhenAll(list.Select(async i =>
            {
                bool acquired = false;
                try
                {
                    await gate.WaitAsync(linked.Token).ConfigureAwait(false);
                    acquired = true;
                    var rc = new RequestContext { UserAgent = _s.UserAgent, Referer = i.Referer, Cookie = i.Cookies };
                    if (!string.IsNullOrEmpty(i.AuthUser)) { rc.User = i.AuthUser; rc.Password = i.GetAuthPassword(); }
                    else if (_accounts.Find(i.Host) is { } a) { rc.User = a.Username; rc.Password = a.Password; }
                    var p = await HttpProber.ProbeAsync(_http.Web, new Uri(i.Url), rc, TimeSpan.FromSeconds(_s.ConnectTimeoutSeconds + _s.ReadTimeoutSeconds), linked.Token).ConfigureAwait(false);
                    if (p.Ok) { i.Availability = Availability.Online; if (p.Length >= 0) i.TotalSize = p.Length; i.ResumeSupported = p.AcceptsRanges; if (i.State == DownloadState.Offline) i.State = DownloadState.Queued; i.Error = null; }
                    else if (p.Gone) { i.Availability = Availability.Offline; i.Error = p.Error; }
                    else { i.Availability = Availability.Error; i.Error = p.Error; }
                }
                catch (OperationCanceledException) { i.Availability = Availability.Unknown; }
                catch (Exception ex) { i.Availability = Availability.Error; i.Error = ex.Message; }
                finally { if (acquired) gate.Release(); }
            })).ConfigureAwait(false);
        }
        finally { if (Interlocked.Decrement(ref _busy) == 0) BusyChanged?.Invoke(false); }
    }
}
