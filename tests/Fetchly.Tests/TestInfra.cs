using System.Net;
using System.Net.Sockets;
using System.Text;
using Fetchly.Core;

namespace Fetchly.Tests;

public sealed class FileSpec
{
    public long Length;
    public bool Ranges = true;
    public bool Chunked;                                  // no Content-Length
    public string? ETag;
    public string? Disposition;
    public string ContentType = "application/octet-stream";
    public Func<int, long, int>? BytesPerSecond;          // (requestIndex, rangeStart) -> throttle, 0 = none
    public Func<int, long?>? FailAfter;                   // requestIndex(1-based) -> abort connection after N body bytes
    public int? StatusOverride;                           // e.g. 404, 503
    public Func<int, int?>? StatusFor;                    // (requestIndex) -> status (null = normal)
    public byte[]? Content;                               // custom bytes (html, playlists); overrides generator
    public volatile int Requests;
    public readonly List<string> RangeHeaders = new();
    public string? LastAuth;
    public string? LastCookie;
    public int Active, MaxActive;
    public readonly object Lock = new();

    public static byte At(long i) => (byte)((i * 31 + (i >> 8) * 17 + 7) & 0xFF);

    public static bool VerifyFile(string path, long expectedLength)
    {
        var fi = new FileInfo(path);
        if (!fi.Exists || fi.Length != expectedLength) return false;
        using var fs = File.OpenRead(path);
        var buf = new byte[256 * 1024];
        long pos = 0;
        int n;
        while ((n = fs.Read(buf, 0, buf.Length)) > 0)
        {
            for (int i = 0; i < n; i++) if (buf[i] != At(pos + i)) return false;
            pos += n;
        }
        return true;
    }
}

/// <summary>Loopback HTTP server with range support, throttling and failure injection.</summary>
public sealed class TestServer : IDisposable
{
    private readonly HttpListener _l;
    private readonly CancellationTokenSource _cts = new();
    public int Port { get; }
    public string Base => $"http://127.0.0.1:{Port}";
    public Dictionary<string, FileSpec> Files { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string> Redirects { get; } = new(StringComparer.OrdinalIgnoreCase);
    public List<string> RequestLog { get; } = new();
    public int TotalActive, MaxTotalActive;
    private readonly object _logLock = new();

    public TestServer()
    {
        for (int attempt = 0; ; attempt++)
        {
            var t = new TcpListener(IPAddress.Loopback, 0); t.Start(); var port = ((IPEndPoint)t.LocalEndpoint).Port; t.Stop();
            var l = new HttpListener();
            l.Prefixes.Add($"http://127.0.0.1:{port}/");
            try { l.Start(); _l = l; Port = port; break; }          // another test process may grab the port in between
            catch (HttpListenerException) when (attempt < 10) { l.Close(); }
        }
        _ = Task.Run(Loop);
    }

    public FileSpec Add(string path, FileSpec spec) { Files[path] = spec; return spec; }
    public FileSpec AddFile(string path, long length, bool ranges = true) => Add(path, new FileSpec { Length = length, Ranges = ranges });
    public FileSpec AddText(string path, string text, string type = "text/html; charset=utf-8")
        => Add(path, new FileSpec { Content = Encoding.UTF8.GetBytes(text), Length = Encoding.UTF8.GetByteCount(text), ContentType = type, Ranges = true });

    private async Task Loop()
    {
        while (!_cts.IsCancellationRequested)
        {
            HttpListenerContext ctx;
            try { ctx = await _l.GetContextAsync(); } catch { return; }
            _ = Task.Run(() => Handle(ctx));
        }
    }

    private async Task Handle(HttpListenerContext ctx)
    {
        FileSpec? spec = null;
        try
        {
            var path = ctx.Request.Url!.AbsolutePath;
            if (Redirects.TryGetValue(path, out var target))
            {
                ctx.Response.StatusCode = 302;
                ctx.Response.RedirectLocation = target;
                ctx.Response.Close();
                return;
            }
            if (!Files.TryGetValue(path, out spec))
            {
                ctx.Response.StatusCode = 404; ctx.Response.Close(); return;
            }
            int idx;
            lock (spec.Lock)
            {
                idx = ++spec.Requests;
                spec.RangeHeaders.Add(ctx.Request.Headers["Range"] ?? "");
                spec.LastAuth = ctx.Request.Headers["Authorization"];
                spec.LastCookie = ctx.Request.Headers["Cookie"];
                spec.Active++; spec.MaxActive = Math.Max(spec.MaxActive, spec.Active);
            }
            lock (_logLock) { RequestLog.Add(path); TotalActive++; MaxTotalActive = Math.Max(MaxTotalActive, TotalActive); }
            try { await Serve(ctx, spec, idx); }
            finally { lock (spec.Lock) spec.Active--; lock (_logLock) TotalActive--; }
        }
        catch { try { ctx.Response.Abort(); } catch { } }
    }

    private async Task Serve(HttpListenerContext ctx, FileSpec spec, int idx)
    {
        var req = ctx.Request; var resp = ctx.Response;
        int? st = spec.StatusFor?.Invoke(idx) ?? spec.StatusOverride;
        if (st != null && st != 200) { resp.StatusCode = st.Value; resp.Close(); return; }

        long total = spec.Content?.Length ?? spec.Length;
        long start = 0, end = total - 1;
        bool partial = false;
        var rh = req.Headers["Range"];
        var ifRange = req.Headers["If-Range"];
        bool ifRangeOk = ifRange == null || (spec.ETag != null && ifRange == spec.ETag);
        if (spec.Ranges && rh != null && rh.StartsWith("bytes=") && ifRangeOk)
        {
            var parts = rh[6..].Split('-');
            if (long.TryParse(parts[0], out var s))
            {
                start = s;
                end = parts.Length > 1 && long.TryParse(parts[1], out var e) ? Math.Min(e, total - 1) : total - 1;
                if (start >= total)
                {
                    resp.StatusCode = 416; resp.Headers["Content-Range"] = $"bytes */{total}"; resp.Close(); return;
                }
                partial = true;
            }
        }
        if (spec.ETag != null) resp.Headers["ETag"] = spec.ETag;
        if (spec.Disposition != null) resp.Headers["Content-Disposition"] = spec.Disposition;
        if (spec.Ranges) resp.Headers["Accept-Ranges"] = "bytes";
        resp.ContentType = spec.ContentType;
        long count = end - start + 1;
        if (partial)
        {
            resp.StatusCode = 206;
            resp.Headers["Content-Range"] = $"bytes {start}-{end}/{total}";
        }
        if (spec.Chunked && !partial) resp.SendChunked = true;
        else resp.ContentLength64 = count;

        long? failAt = spec.FailAfter?.Invoke(idx);
        int bps = spec.BytesPerSecond?.Invoke(idx, start) ?? 0;
        var buf = new byte[16 * 1024];
        long sent = 0;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (sent < count)
        {
            int n = (int)Math.Min(buf.Length, count - sent);
            if (failAt != null && sent + n > failAt) n = (int)Math.Max(0, failAt.Value - sent);
            if (spec.Content != null) Buffer.BlockCopy(spec.Content, (int)(start + sent), buf, 0, n);
            else for (int i = 0; i < n; i++) buf[i] = FileSpec.At(start + sent + i);
            try { await resp.OutputStream.WriteAsync(buf.AsMemory(0, n)); }
            catch { return; }
            sent += n;
            if (failAt != null && sent >= failAt) { resp.Abort(); return; }
            if (bps > 0)
            {
                var due = TimeSpan.FromSeconds((double)sent / bps) - sw.Elapsed;
                if (due > TimeSpan.Zero) await Task.Delay(due);
            }
        }
        resp.Close();
    }

    public void Dispose()
    {
        _cts.Cancel();
        try { _l.Abort(); } catch { }
    }
}

public sealed class TempDir : IDisposable
{
    public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "fetchly-tests-" + Guid.NewGuid().ToString("N")[..10]);
    public TempDir() { Directory.CreateDirectory(Path); }
    public string Sub(string name) => Directory.CreateDirectory(System.IO.Path.Combine(Path, name)).FullName;
    public void Dispose() { try { Directory.Delete(Path, true); } catch { } }
}

public static class Env
{
    public static AppSettings Settings(Action<AppSettings>? tweak = null)
    {
        var s = new AppSettings { ProxyMode = ProxyMode.None, ConnectTimeoutSeconds = 5, ReadTimeoutSeconds = 10, MaxRetriesPerConnection = 3 };
        tweak?.Invoke(s);
        return s;
    }

    public static JobContext Ctx(DownloadItem item, string folder, HttpClientProvider http, Action<JobContextBuilder>? tweak = null)
    {
        var b = new JobContextBuilder();
        tweak?.Invoke(b);
        return new JobContext
        {
            Item = item,
            Folder = folder,
            Http = http,
            Request = new RequestContext { UserAgent = "FetchlyTest" },
            GlobalLimiter = b.Global ?? new RateLimiter(),
            ItemLimiter = b.ItemLimit > 0 ? new RateLimiter { BytesPerSecond = b.ItemLimit } : null,
            MaxConnections = b.MaxConnections,
            MinSegmentSize = b.MinSegment,
            MaxRetries = b.MaxRetries,
            ConnectTimeout = TimeSpan.FromSeconds(5),
            ReadTimeout = TimeSpan.FromSeconds(b.ReadTimeoutSeconds),
            ExistsPolicy = b.Policy,
            SetFileTime = false,
            Settings = b.Settings,
            Torrent = b.Torrent
        };
    }

    public static async Task<bool> WaitFor(Func<bool> cond, int timeoutMs = 15000)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            if (cond()) return true;
            await Task.Delay(25);
        }
        return cond();
    }
}

public sealed class JobContextBuilder
{
    public int MaxConnections = 4;
    public long MinSegment = 256 * 1024;
    public int MaxRetries = 3;
    public int ReadTimeoutSeconds = 10;
    public long ItemLimit;
    public RateLimiter? Global;
    public FileExistsPolicy Policy = FileExistsPolicy.AutoRename;
    public AppSettings? Settings;
    public TorrentService? Torrent;
}
