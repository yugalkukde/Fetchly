using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;

namespace Fetchly.Core;

// ---------------------------------------------------------------- exceptions

public class HttpStatusException : IOException
{
    public HttpStatusCode Status { get; }
    public HttpStatusException(HttpStatusCode status, string? message = null)
        : base(message ?? $"HTTP {(int)status} {status}") { Status = status; }

    public bool IsTransient => (int)Status is 408 or 425 or 429 or 500 or 502 or 503 or 504 or 520 or 521 or 522 or 523 or 524;
}

/// <summary>Not worth retrying (disk full, access denied, 404, ...).</summary>
public sealed class FatalJobException : Exception
{
    public bool Offline { get; }
    public FatalJobException(string message, Exception? inner = null, bool offline = false) : base(message, inner) { Offline = offline; }
}

internal sealed class RangeUnsupportedException : Exception { }
internal sealed class ServerChangedException : Exception { public ServerChangedException(string m) : base(m) { } }

// ---------------------------------------------------------------- rate limiting

/// <summary>Shared token-bucket style limiter. Safe for many concurrent readers.</summary>
public sealed class RateLimiter
{
    private long _limit;
    private readonly object _lock = new();
    private double _next;

    public long BytesPerSecond
    {
        get => Interlocked.Read(ref _limit);
        set => Interlocked.Exchange(ref _limit, Math.Max(0, value));
    }

    public async ValueTask WaitAsync(int bytes, CancellationToken ct)
    {
        long limit = BytesPerSecond;
        if (limit <= 0 || bytes <= 0) return;
        double wait;
        lock (_lock)
        {
            double now = Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;
            const double burst = 0.25;                       // seconds of credit we may hoard
            if (_next < now - burst) _next = now - burst;
            _next += bytes / (double)limit;
            wait = _next - now;
        }
        if (wait > 0.002) await Task.Delay(TimeSpan.FromSeconds(wait), ct).ConfigureAwait(false);
    }
}

// ---------------------------------------------------------------- request context

/// <summary>Everything that decorates an outgoing request for one link.</summary>
public sealed class RequestContext
{
    public string UserAgent { get; set; } = "";
    public string? Referer { get; set; }
    public string? Cookie { get; set; }
    public List<string> Headers { get; set; } = new();
    public string? User { get; set; }
    public string? Password { get; set; }

    private static readonly HashSet<string> Forbidden = new(StringComparer.OrdinalIgnoreCase)
        { "host", "range", "content-length", "transfer-encoding", "connection", "if-range" };

    public void Apply(HttpRequestMessage req)
    {
        if (!string.IsNullOrWhiteSpace(UserAgent)) req.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
        if (!string.IsNullOrWhiteSpace(Referer) && Uri.TryCreate(Referer, UriKind.Absolute, out var r)) req.Headers.Referrer = r;
        if (!string.IsNullOrWhiteSpace(Cookie)) req.Headers.TryAddWithoutValidation("Cookie", Cookie);
        if (!string.IsNullOrEmpty(User))
        {
            var raw = Encoding.UTF8.GetBytes($"{User}:{Password}");
            req.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(raw));
        }
        foreach (var h in Headers)
        {
            int i = h.IndexOf(':');
            if (i <= 0) continue;
            var name = h[..i].Trim();
            if (name.Length == 0 || Forbidden.Contains(name)) continue;
            req.Headers.TryAddWithoutValidation(name, h[(i + 1)..].Trim());
        }
        req.Headers.TryAddWithoutValidation("Accept", "*/*");
    }

    /// <summary>A copy that only carries credentials/cookies/custom headers when <paramref name="target"/> is on the same host as <paramref name="origin"/>.</summary>
    public RequestContext ForTarget(Uri origin, Uri target)
    {
        var c = Clone();
        if (!string.Equals(origin.Host, target.Host, StringComparison.OrdinalIgnoreCase))
        {
            c.User = null; c.Password = null; c.Cookie = null; c.Headers = new List<string>();
        }
        return c;
    }

    public RequestContext Clone() => new()
    {
        UserAgent = UserAgent, Referer = Referer, Cookie = Cookie, Headers = new List<string>(Headers), User = User, Password = Password
    };
}

// ---------------------------------------------------------------- http clients

/// <summary>
/// Owns the HttpClients. They are rebuilt when proxy / timeout settings change.
/// "Download" never decompresses (ranges and sizes must be byte-exact); "Web" is for crawling pages.
/// </summary>
public sealed class HttpClientProvider : IDisposable
{
    private readonly Func<AppSettings> _settings;
    private readonly object _lock = new();
    private HttpClient? _download, _web;
    private string _signature = "";
    private readonly List<(HttpClient c, DateTime due)> _retired = new();

    public HttpClientProvider(AppSettings settings) : this(() => settings) { }
    public HttpClientProvider(Func<AppSettings> settings) { _settings = settings; }

    private string Signature(AppSettings s)
        => string.Join("|", s.ProxyMode, s.ProxyType, s.ProxyHost, s.ProxyPort, s.ProxyUser, s.ProxyPasswordEnc, s.ConnectTimeoutSeconds);

    public HttpClient Download { get { Ensure(); return _download!; } }
    public HttpClient Web { get { Ensure(); return _web!; } }

    private void Ensure()
    {
        lock (_lock)
        {
            var s = _settings();
            var sig = Signature(s);
            if (_download != null && sig == _signature)
            {
                return;
            }
            if (_download != null) { Retire(_download); Retire(_web!); }
            _signature = sig;
            _download = Build(s, decompress: false, timeout: Timeout.InfiniteTimeSpan);
            _web = Build(s, decompress: true, timeout: TimeSpan.FromSeconds(Math.Max(20, s.ConnectTimeoutSeconds + 15)));
            var now = DateTime.UtcNow;
            _retired.RemoveAll(r => { if (r.due < now) { try { r.c.Dispose(); } catch { } return true; } return false; });
        }
    }

    private void Retire(HttpClient c) => _retired.Add((c, DateTime.UtcNow.AddMinutes(10)));

    private static HttpClient Build(AppSettings s, bool decompress, TimeSpan timeout)
    {
        var h = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,          // redirects are followed by SafeRedirectHandler so credentials never leave their host
            UseCookies = false,
            AutomaticDecompression = decompress ? DecompressionMethods.All : DecompressionMethods.None,
            ConnectTimeout = TimeSpan.FromSeconds(s.ConnectTimeoutSeconds),
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            PooledConnectionIdleTimeout = TimeSpan.FromSeconds(30),
            EnableMultipleHttp2Connections = true,
            ResponseHeaderEncodingSelector = (_, _) => Encoding.UTF8,
        };
        switch (s.ProxyMode)
        {
            case ProxyMode.None: h.UseProxy = false; break;
            case ProxyMode.System: h.UseProxy = true; h.Proxy = null; break;
            case ProxyMode.Custom:
                if (!string.IsNullOrWhiteSpace(s.ProxyHost))
                {
                    var scheme = s.ProxyType == ProxyType.Socks5 ? "socks5" : "http";
                    var wp = new WebProxy(new Uri($"{scheme}://{s.ProxyHost.Trim()}:{s.ProxyPort}"));
                    if (!string.IsNullOrEmpty(s.ProxyUser)) wp.Credentials = new NetworkCredential(s.ProxyUser, s.ProxyPassword);
                    h.UseProxy = true; h.Proxy = wp;
                }
                break;
        }
        var c = new HttpClient(new SafeRedirectHandler(h), true)
        {
            Timeout = timeout,
            DefaultRequestVersion = HttpVersion.Version11,                  // HTTP/1.1: one TCP connection per segment
            DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower
        };
        return c;
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _download?.Dispose(); _web?.Dispose();
            foreach (var r in _retired) { try { r.c.Dispose(); } catch { } }
            _retired.Clear();
        }
    }
}

// ---------------------------------------------------------------- content-disposition

public static class ContentDispositionParser
{
    public static string? ParseFileName(string? header)
    {
        if (string.IsNullOrWhiteSpace(header)) return null;

        // RFC 5987/6266:  filename*=UTF-8''%e2%82%ac%20rates.txt
        var star = Regex.Match(header, @"filename\*\s*=\s*([^';]*)'[^';]*'([^;]+)", RegexOptions.IgnoreCase);
        if (star.Success)
        {
            var name = PercentDecode(star.Groups[2].Value.Trim().Trim('"'), star.Groups[1].Value.Trim());
            if (!string.IsNullOrWhiteSpace(name)) return name;
        }

        var q = Regex.Match(header, "filename\\s*=\\s*\"((?:[^\"\\\\]|\\\\.)*)\"", RegexOptions.IgnoreCase);
        string? raw = null;
        // only \" is unescaped: a lone backslash is a Windows path separator (IIS sends filename="C:\dir\a.txt"), not an escape
        if (q.Success) raw = q.Groups[1].Value.Replace("\\\"", "\"");
        else
        {
            var t = Regex.Match(header, @"filename\s*=\s*([^;]+)", RegexOptions.IgnoreCase);
            if (t.Success) raw = t.Groups[1].Value.Trim();
        }
        if (string.IsNullOrWhiteSpace(raw)) return null;

        // MIME encoded-word: =?UTF-8?B?....?=  or =?UTF-8?Q?....?=
        var ew = Regex.Match(raw, @"^=\?([^?]+)\?([bBqQ])\?([^?]*)\?=$");
        if (ew.Success)
        {
            try
            {
                var enc = GetEncoding(ew.Groups[1].Value);
                if (ew.Groups[2].Value.ToUpperInvariant() == "B")
                    return enc.GetString(Convert.FromBase64String(ew.Groups[3].Value));
                return PercentDecode(ew.Groups[3].Value.Replace('_', ' ').Replace('=', '%'), ew.Groups[1].Value);
            }
            catch { /* fall through to raw */ }
        }
        // Some servers percent-encode inside a plain filename=
        if (raw.Contains('%') && Regex.IsMatch(raw, "%[0-9A-Fa-f]{2}"))
        {
            var dec = PercentDecode(raw, "UTF-8");
            if (!string.IsNullOrEmpty(dec) && !dec.Contains('\uFFFD')) return dec;
        }
        return raw;
    }

    private static Encoding GetEncoding(string charset)
    {
        try { return string.IsNullOrWhiteSpace(charset) ? Encoding.UTF8 : Encoding.GetEncoding(charset); }
        catch { return Encoding.UTF8; }
    }

    private static string PercentDecode(string s, string charset)
    {
        var enc = GetEncoding(charset);
        var bytes = new List<byte>(s.Length);
        for (int i = 0; i < s.Length; i++)
        {
            if (s[i] == '%' && i + 2 < s.Length && Uri.IsHexDigit(s[i + 1]) && Uri.IsHexDigit(s[i + 2]))
            {
                bytes.Add(Convert.ToByte(s.Substring(i + 1, 2), 16));
                i += 2;
            }
            else bytes.AddRange(Encoding.UTF8.GetBytes(s[i].ToString()));
        }
        return enc.GetString(bytes.ToArray());
    }
}

// ---------------------------------------------------------------- probing

public sealed class ProbeResult
{
    public bool Ok { get; set; }
    public HttpStatusCode? Status { get; set; }
    public string? Error { get; set; }
    /// <summary>True when the server clearly says the file does not exist (404/410).</summary>
    public bool Gone { get; set; }
    public long Length { get; set; } = -1;
    public bool AcceptsRanges { get; set; }
    public string? FileName { get; set; }
    public string? ContentType { get; set; }
    public string? ETag { get; set; }
    public string? LastModified { get; set; }
    public Uri? FinalUri { get; set; }
    public bool IsHtml => ContentType != null && (ContentType.Contains("html", StringComparison.OrdinalIgnoreCase) || ContentType.Contains("xhtml", StringComparison.OrdinalIgnoreCase));
    public bool IsHls
    {
        get
        {
            if (ContentType != null && (ContentType.Contains("mpegurl", StringComparison.OrdinalIgnoreCase))) return true;
            return FinalUri != null && FinalUri.AbsolutePath.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase);
        }
    }
}

public static class HttpProber
{
    public static async Task<ProbeResult> ProbeAsync(HttpClient client, Uri uri, RequestContext ctx, TimeSpan timeout, CancellationToken ct)
    {
        var first = await SendProbe(client, uri, ctx, timeout, withRange: true, ct).ConfigureAwait(false);
        if (first.Ok || first.Gone) return first;
        // Some servers reject Range outright – retry once without it unless the failure was auth/permission.
        if (first.Status is { } st && (int)st is 400 or 405 or 406 or 501 or 500 or 502)
        {
            var second = await SendProbe(client, uri, ctx, timeout, withRange: false, ct).ConfigureAwait(false);
            if (second.Ok) return second;
        }
        return first;
    }

    private static async Task<ProbeResult> SendProbe(HttpClient client, Uri uri, RequestContext ctx, TimeSpan timeout, bool withRange, CancellationToken ct)
    {
        var r = new ProbeResult();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, uri);
            ctx.Apply(req);
            req.Headers.TryAddWithoutValidation("Accept-Encoding", "identity");
            if (withRange) req.Headers.Range = new RangeHeaderValue(0, 0);
            using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);

            r.Status = resp.StatusCode;
            r.FinalUri = resp.RequestMessage?.RequestUri ?? uri;
            r.ContentType = resp.Content.Headers.ContentType?.MediaType;
            r.ETag = resp.Headers.ETag?.ToString();
            r.LastModified = resp.Content.Headers.LastModified?.ToString("R");
            if (resp.Content.Headers.NonValidated.TryGetValues("Content-Disposition", out var cd))
                r.FileName = ContentDispositionParser.ParseFileName(cd.ToString());
            if (string.IsNullOrWhiteSpace(r.FileName) && r.FinalUri != null) r.FileName = FileNameUtil.FromUri(r.FinalUri);

            switch ((int)resp.StatusCode)
            {
                case 206:
                    {
                        var cr = resp.Content.Headers.ContentRange;
                        r.AcceptsRanges = true;
                        r.Length = cr?.Length ?? -1;
                        if (cr == null || cr.Length == null)
                        {
                            // malformed 206: don't trust ranges
                            r.AcceptsRanges = false;
                            r.Length = -1;
                        }
                        r.Ok = true;
                        break;
                    }
                case 200:
                    r.Ok = true;
                    r.Length = resp.Content.Headers.ContentLength ?? -1;
                    r.AcceptsRanges = false;                 // 200 to a Range request: ranges are not honoured
                    if (!withRange && resp.Headers.AcceptRanges.Contains("bytes") && r.Length > 0) r.AcceptsRanges = true;
                    break;
                case 416:                                    // empty file
                    r.Ok = true; r.Length = 0; r.AcceptsRanges = false;
                    break;
                case 404:
                case 410:
                    r.Gone = true; r.Error = $"HTTP {(int)resp.StatusCode}";
                    break;
                case 401: r.Error = "Authentication required (HTTP 401)"; break;
                case 403: r.Error = "Access denied (HTTP 403)"; break;
                default: r.Error = $"HTTP {(int)resp.StatusCode} {resp.ReasonPhrase}"; break;
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            r.Error = "Connection timed out";
        }
        catch (HttpRequestException ex)
        {
            r.Error = DescribeNetworkError(ex);
        }
        catch (IOException ex) { r.Error = ex.Message; }
        catch (InvalidOperationException ex) { r.Error = ex.Message; }          // unsupported scheme etc.
        return r;
    }

    public static string DescribeNetworkError(Exception ex)
    {
        for (Exception? e = ex; e != null; e = e.InnerException)
        {
            if (e is SocketException se)
            {
                return se.SocketErrorCode switch
                {
                    SocketError.HostNotFound or SocketError.NoData => "Host not found",
                    SocketError.ConnectionRefused => "Connection refused",
                    SocketError.TimedOut => "Connection timed out",
                    SocketError.NetworkUnreachable or SocketError.HostUnreachable => "Network unreachable",
                    SocketError.ConnectionReset => "Connection reset",
                    _ => se.Message
                };
            }
            if (e is System.Security.Authentication.AuthenticationException) return "TLS/SSL error: " + e.Message;
        }
        return ex.Message;
    }
}

/// <summary>
/// Follows redirects itself. Same-host redirects keep every header (incl. Authorization, Range, cookies);
/// cross-host redirects keep only harmless headers so credentials, cookies and API keys never leak to another site.
/// </summary>
public sealed class SafeRedirectHandler : DelegatingHandler
{
    private static readonly HashSet<string> SafeCrossHost = new(StringComparer.OrdinalIgnoreCase)
        { "User-Agent", "Accept", "Accept-Encoding", "Accept-Language", "Range", "If-Range", "Referer" };

    public SafeRedirectHandler(HttpMessageHandler inner) : base(inner) { }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var current = request;
        for (int hop = 0; ; hop++)
        {
            var resp = await base.SendAsync(current, ct).ConfigureAwait(false);
            int code = (int)resp.StatusCode;
            bool redirect = code is 301 or 302 or 303 or 307 or 308;
            var loc = resp.Headers.Location;
            if (!redirect || loc == null || current.Method != HttpMethod.Get)
            {
                resp.RequestMessage = current;
                return resp;
            }
            if (hop >= 20) { resp.Dispose(); throw new HttpRequestException("Too many redirects"); }
            var target = loc.IsAbsoluteUri ? loc : new Uri(current.RequestUri!, loc);
            if (target.Scheme is not ("http" or "https")) { resp.Dispose(); throw new HttpRequestException("Redirect to unsupported scheme " + target.Scheme); }
            // never downgrade silently from https to http for credentialed requests
            bool sameHost = string.Equals(target.Host, current.RequestUri!.Host, StringComparison.OrdinalIgnoreCase)
                            && target.Port == current.RequestUri.Port && target.Scheme == current.RequestUri.Scheme;
            var next = new HttpRequestMessage(HttpMethod.Get, target) { Version = current.Version, VersionPolicy = current.VersionPolicy };
            foreach (var h in current.Headers)
                if (sameHost || SafeCrossHost.Contains(h.Key)) next.Headers.TryAddWithoutValidation(h.Key, h.Value);
            resp.Dispose();
            if (!ReferenceEquals(current, request)) current.Dispose();
            current = next;
        }
    }
}
