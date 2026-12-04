using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Fetchly.Core;

public sealed class HttpRequestInfo
{
    public string Method { get; set; } = "";
    public string Path { get; set; } = "";
    public Dictionary<string, string> Query { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string> Headers { get; } = new(StringComparer.OrdinalIgnoreCase);
    public byte[] Body { get; set; } = Array.Empty<byte>();

    public string BodyText => Encoding.UTF8.GetString(Body);

    public Dictionary<string, string> Form()
    {
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        ParseUrlEncoded(BodyText, d);
        return d;
    }

    public static void ParseUrlEncoded(string s, Dictionary<string, string> into)
    {
        foreach (var pair in s.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int i = pair.IndexOf('=');
            var k = i < 0 ? pair : pair[..i];
            var v = i < 0 ? "" : pair[(i + 1)..];
            into[Decode(k)] = Decode(v);
        }
    }

    private static string Decode(string s)
    {
        try { return Uri.UnescapeDataString(s.Replace('+', ' ')); } catch { return s; }
    }
}

public sealed class HttpResponseInfo
{
    public int Status { get; set; } = 200;
    public string ContentType { get; set; } = "text/plain; charset=utf-8";
    public byte[] Body { get; set; } = Array.Empty<byte>();
    public Dictionary<string, string> Headers { get; } = new();

    public static HttpResponseInfo Text(string text, int status = 200, string type = "text/plain; charset=utf-8")
        => new() { Status = status, ContentType = type, Body = Encoding.UTF8.GetBytes(text) };

    public static HttpResponseInfo Json(object o, int status = 200)
        => new() { Status = status, ContentType = "application/json; charset=utf-8", Body = JsonSerializer.SerializeToUtf8Bytes(o) };
}

/// <summary>A deliberately tiny loopback-only HTTP/1.1 server (Connection: close).</summary>
public sealed class MiniHttpServer : IDisposable
{
    private readonly TcpListener _listener;
    private readonly Func<HttpRequestInfo, Task<HttpResponseInfo>> _handler;
    private readonly CancellationTokenSource _cts = new();
    public int Port { get; private set; }

    private const int MaxHeader = 32 * 1024;
    private const int MaxBody = 4 * 1024 * 1024;

    public MiniHttpServer(int port, Func<HttpRequestInfo, Task<HttpResponseInfo>> handler)
    {
        _listener = new TcpListener(IPAddress.Loopback, port);
        _handler = handler;
        Port = port;
    }

    public void Start()
    {
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _ = Task.Run(AcceptLoop);
    }

    private async Task AcceptLoop()
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient c;
            try { c = await _listener.AcceptTcpClientAsync(_cts.Token).ConfigureAwait(false); }
            catch { return; }
            _ = Task.Run(() => HandleClient(c));
        }
    }

    private async Task HandleClient(TcpClient client)
    {
        using (client)
        {
            try
            {
                client.NoDelay = true;
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
                cts.CancelAfter(TimeSpan.FromSeconds(15));
                var stream = client.GetStream();
                var req = await ReadRequest(stream, cts.Token).ConfigureAwait(false);
                HttpResponseInfo resp;
                if (req == null) resp = HttpResponseInfo.Text("Bad request", 400);
                else
                {
                    try { resp = await _handler(req).ConfigureAwait(false); }
                    catch (Exception ex) { Log.Error("Remote handler failed", ex); resp = HttpResponseInfo.Text("Internal error", 500); }
                }
                await WriteResponse(stream, resp, cts.Token).ConfigureAwait(false);
            }
            catch { /* client went away */ }
        }
    }

    private static async Task<HttpRequestInfo?> ReadRequest(NetworkStream stream, CancellationToken ct)
    {
        var buf = new byte[MaxHeader];
        int len = 0, headerEnd = -1;
        while (headerEnd < 0)
        {
            if (len >= buf.Length) return null;
            int n = await stream.ReadAsync(buf.AsMemory(len, buf.Length - len), ct).ConfigureAwait(false);
            if (n == 0) return null;
            len += n;
            headerEnd = IndexOf(buf, len, "\r\n\r\n"u8);
        }
        var head = Encoding.Latin1.GetString(buf, 0, headerEnd);
        var lines = head.Split("\r\n");
        var first = lines[0].Split(' ');
        if (first.Length < 2) return null;
        var req = new HttpRequestInfo { Method = first[0].ToUpperInvariant() };
        var target = first[1];
        int q = target.IndexOf('?');
        req.Path = q < 0 ? target : target[..q];
        if (q >= 0) HttpRequestInfo.ParseUrlEncoded(target[(q + 1)..], req.Query);
        for (int i = 1; i < lines.Length; i++)
        {
            int c = lines[i].IndexOf(':');
            if (c > 0) req.Headers[lines[i][..c].Trim()] = lines[i][(c + 1)..].Trim();
        }
        int bodyStart = headerEnd + 4;
        long contentLength = 0;
        if (req.Headers.TryGetValue("Content-Length", out var cl)) long.TryParse(cl, out contentLength);
        if (contentLength < 0 || contentLength > MaxBody) return null;
        var body = new byte[contentLength];
        int have = Math.Min((int)contentLength, len - bodyStart);
        if (have > 0) Buffer.BlockCopy(buf, bodyStart, body, 0, have);
        int pos = have;
        while (pos < contentLength)
        {
            int n = await stream.ReadAsync(body.AsMemory(pos, (int)contentLength - pos), ct).ConfigureAwait(false);
            if (n == 0) return null;
            pos += n;
        }
        req.Body = body;
        return req;
    }

    private static int IndexOf(byte[] buf, int len, ReadOnlySpan<byte> pattern)
        => buf.AsSpan(0, len).IndexOf(pattern);

    private static async Task WriteResponse(NetworkStream stream, HttpResponseInfo r, CancellationToken ct)
    {
        var sb = new StringBuilder();
        sb.Append($"HTTP/1.1 {r.Status} {Reason(r.Status)}\r\n");
        sb.Append($"Content-Type: {r.ContentType}\r\n");
        sb.Append($"Content-Length: {r.Body.Length}\r\n");
        sb.Append("Connection: close\r\n");
        sb.Append("Access-Control-Allow-Origin: *\r\n");
        sb.Append("Access-Control-Allow-Methods: GET, POST, OPTIONS\r\n");
        sb.Append("Access-Control-Allow-Headers: *, X-Fetchly-Token, Authorization, Content-Type\r\n");
        sb.Append("Access-Control-Allow-Private-Network: true\r\n");
        foreach (var h in r.Headers) sb.Append($"{h.Key}: {h.Value}\r\n");
        sb.Append("\r\n");
        await stream.WriteAsync(Encoding.Latin1.GetBytes(sb.ToString()), ct).ConfigureAwait(false);
        if (r.Body.Length > 0) await stream.WriteAsync(r.Body, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    private static string Reason(int s) => s switch
    {
        200 => "OK", 204 => "No Content", 400 => "Bad Request", 401 => "Unauthorized", 403 => "Forbidden",
        404 => "Not Found", 405 => "Method Not Allowed", 500 => "Internal Server Error", _ => "Status"
    };

    public void Dispose()
    {
        _cts.Cancel();
        try { _listener.Stop(); } catch { }
    }
}

/// <summary>Click'n'Load (port 9666) and a token-protected JSON API for scripts/extensions.</summary>
public sealed class RemoteServices : IDisposable
{
    private readonly AppSettings _s;
    private readonly LinkGrabber _grabber;
    private readonly DownloadManager _dm;
    private MiniHttpServer? _cnl, _api;
    private int _cnlPort, _apiPort;

    public string CnlStatus { get; private set; } = "Stopped";
    public string ApiStatus { get; private set; } = "Stopped";
    public event Action<string, int>? LinksReceived;      // source, url count

    public RemoteServices(AppSettings s, LinkGrabber grabber, DownloadManager dm)
    {
        _s = s; _grabber = grabber; _dm = dm;
    }

    /// <summary>Starts/stops servers so they match the current settings.</summary>
    public void Apply()
    {
        Reconfigure(ref _cnl, ref _cnlPort, _s.ClickNLoadEnabled, _s.ClickNLoadPort, HandleCnl, st => CnlStatus = st, "Click'n'Load");
        Reconfigure(ref _api, ref _apiPort, _s.ApiEnabled, _s.ApiPort, HandleApi, st => ApiStatus = st, "API");
    }

    private static void Reconfigure(ref MiniHttpServer? server, ref int currentPort, bool enabled, int port,
        Func<HttpRequestInfo, Task<HttpResponseInfo>> handler, Action<string> setStatus, string label)
    {
        if (server != null && (!enabled || currentPort != port)) { server.Dispose(); server = null; setStatus("Stopped"); }
        if (!enabled || server != null) return;
        try
        {
            var s = new MiniHttpServer(port, handler);
            s.Start();
            server = s; currentPort = port;
            setStatus($"Listening on 127.0.0.1:{s.Port}");
            Log.Info($"{label} listening on 127.0.0.1:{s.Port}");
        }
        catch (Exception ex)
        {
            setStatus(ex is SocketException { SocketErrorCode: SocketError.AddressAlreadyInUse } ? $"Port {port} is already in use" : "Failed: " + ex.Message);
            Log.Warn($"{label} could not start: {ex.Message}");
        }
    }

    private static bool HostOk(HttpRequestInfo r)
    {
        // DNS-rebinding guard: only accept requests addressed to the loopback interface
        if (!r.Headers.TryGetValue("Host", out var h)) return true;      // HTTP/1.0 clients
        var host = h.StartsWith('[') ? h[..(h.IndexOf(']') + 1)] : h.Split(':')[0];
        return host is "127.0.0.1" or "localhost" or "[::1]";
    }

    // ---------------------------------------------------------------- Click'n'Load

    public async Task<HttpResponseInfo> HandleCnl(HttpRequestInfo r)
    {
        if (r.Method == "OPTIONS") return new HttpResponseInfo { Status = 204 };
        if (!HostOk(r)) return HttpResponseInfo.Text("Forbidden", 403);
        var path = r.Path.TrimEnd('/').ToLowerInvariant();
        switch (path)
        {
            case "":
            case "/flash":
                return HttpResponseInfo.Text("JDownloader\r\n");
            case "/jdcheck.js":
                return HttpResponseInfo.Text("jdownloader=true;\r\nvar version='17461';\r\n", 200, "text/javascript; charset=utf-8");
            case "/flash/checksupportforurl":
                return HttpResponseInfo.Text(r.Query.TryGetValue("url", out var u) && LinkParser.Normalize(u, out _, out _) != null ? "true" : "false");
            case "/flash/add":
                {
                    if (r.Method != "POST") return HttpResponseInfo.Text("POST required", 405);
                    var f = r.Form();
                    var req = new AddLinksRequest
                    {
                        Text = f.GetValueOrDefault("urls") ?? "",
                        PackageName = NullIfEmpty(f.GetValueOrDefault("package")),
                        Password = NullIfEmpty(f.GetValueOrDefault("passwords")),
                        Referer = NullIfEmpty(f.GetValueOrDefault("source")),
                        Source = "Click'n'Load",
                        // "autostart" is deliberately ignored: any web page can POST to this port, so links only ever land in the Link Grabber
                    };
                    return Enqueue(req);
                }
            case "/flash/addcrypted2":
                {
                    if (r.Method != "POST") return HttpResponseInfo.Text("POST required", 405);
                    var f = r.Form();
                    var text = DecryptClickNLoad(f.GetValueOrDefault("jk") ?? "", f.GetValueOrDefault("crypted") ?? "");
                    if (text == null) return HttpResponseInfo.Text("failed\r\ncould not decrypt", 500);
                    var req = new AddLinksRequest
                    {
                        Text = text,
                        PackageName = NullIfEmpty(f.GetValueOrDefault("package")),
                        Password = NullIfEmpty(f.GetValueOrDefault("passwords")),
                        Referer = NullIfEmpty(f.GetValueOrDefault("source")),
                        Source = "Click'n'Load"
                    };
                    return Enqueue(req);
                }
            case "/flash/addcrypted":
                return HttpResponseInfo.Text("failed\r\nDLC containers are not supported", 500);
        }
        await Task.CompletedTask;
        return HttpResponseInfo.Text("Not found", 404);
    }

    private static string? NullIfEmpty(string? s) => string.IsNullOrWhiteSpace(s) ? null : s;

    private HttpResponseInfo Enqueue(AddLinksRequest req)
    {
        var urls = LinkParser.ExtractUrls(req.Text);
        if (urls.Count == 0) return HttpResponseInfo.Text("failed\r\nno links", 500);
        _ = Task.Run(async () =>
        {
            try { await _grabber.AddAsync(req).ConfigureAwait(false); }
            catch (Exception ex) { Log.Error("Remote add failed", ex); }
        });
        LinksReceived?.Invoke(req.Source ?? "Remote", urls.Count);
        return HttpResponseInfo.Text("success\r\n");
    }

    /// <summary>Click'n'Load v2: AES-128-CBC (key = IV = jk), base64 payload.</summary>
    public static string? DecryptClickNLoad(string jk, string crypted)
    {
        try
        {
            var m = Regex.Match(jk, @"return\s*[""']([0-9a-fA-F]{32})[""']");
            string hex = m.Success ? m.Groups[1].Value : (Regex.IsMatch(jk.Trim(), "^[0-9a-fA-F]{32}$") ? jk.Trim() : "");
            if (hex.Length != 32) return null;
            var key = Convert.FromHexString(hex);
            var data = Convert.FromBase64String(crypted.Replace(' ', '+').Trim());
            if (data.Length == 0 || data.Length % 16 != 0) return null;
            using var aes = Aes.Create();
            aes.Mode = CipherMode.CBC; aes.Padding = PaddingMode.None; aes.Key = key; aes.IV = key;
            var plain = aes.CreateDecryptor().TransformFinalBlock(data, 0, data.Length);
            var text = Encoding.UTF8.GetString(plain).TrimEnd('\0');
            // strip PKCS#7-style padding bytes some senders add
            text = text.TrimEnd(Enumerable.Range(1, 16).Select(i => (char)i).Where(c => c != '\n' && c != '\r').ToArray());
            return text;
        }
        catch { return null; }
    }

    // ---------------------------------------------------------------- JSON API

    public async Task<HttpResponseInfo> HandleApi(HttpRequestInfo r)
    {
        if (r.Method == "OPTIONS") return new HttpResponseInfo { Status = 204 };
        if (!HostOk(r)) return HttpResponseInfo.Text("Forbidden", 403);

        string? token = r.Headers.GetValueOrDefault("X-Fetchly-Token");
        if (string.IsNullOrEmpty(token) && r.Headers.TryGetValue("Authorization", out var auth) && auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            token = auth[7..].Trim();
        if (string.IsNullOrEmpty(token) || !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(token), Encoding.UTF8.GetBytes(_s.ApiToken)))
            return HttpResponseInfo.Json(new { error = "unauthorized" }, 401);

        switch (r.Path.TrimEnd('/').ToLowerInvariant())
        {
            case "/api/status":
                return HttpResponseInfo.Json(new
                {
                    running = _dm.IsRunning,
                    speed = _dm.TotalSpeed,
                    active = _dm.ActiveCount,
                    items = _dm.List.ItemCount,
                    grabber = _grabber.List.ItemCount,
                    remainingBytes = _dm.RemainingBytes
                });
            case "/api/add":
                {
                    if (r.Method != "POST") return HttpResponseInfo.Json(new { error = "POST required" }, 405);
                    try
                    {
                        using var doc = JsonDocument.Parse(r.Body);
                        var root = doc.RootElement;
                        var req = new AddLinksRequest { Source = "API" };
                        if (root.TryGetProperty("urls", out var urls) && urls.ValueKind == JsonValueKind.Array)
                            req.Urls.AddRange(urls.EnumerateArray().Select(x => x.GetString() ?? "").Where(x => x.Length > 0));
                        if (root.TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.String) req.Text = t.GetString() ?? "";
                        if (root.TryGetProperty("package", out var p) && p.ValueKind == JsonValueKind.String) req.PackageName = NullIfEmpty(p.GetString());
                        if (root.TryGetProperty("folder", out var fo) && fo.ValueKind == JsonValueKind.String) req.Folder = NullIfEmpty(fo.GetString());
                        if (root.TryGetProperty("referer", out var rf) && rf.ValueKind == JsonValueKind.String) req.Referer = NullIfEmpty(rf.GetString());
                        if (root.TryGetProperty("start", out var st) && st.ValueKind == JsonValueKind.True) { req.AutoConfirm = true; req.AutoStart = true; }
                        var count = LinkParser.ExtractUrls(req.Text).Count + req.Urls.Count;
                        if (count == 0) return HttpResponseInfo.Json(new { error = "no links" }, 400);
                        _ = Task.Run(async () => { try { await _grabber.AddAsync(req).ConfigureAwait(false); } catch (Exception ex) { Log.Error("API add failed", ex); } });
                        LinksReceived?.Invoke("API", count);
                        return HttpResponseInfo.Json(new { ok = true, queued = count });
                    }
                    catch (JsonException) { return HttpResponseInfo.Json(new { error = "invalid json" }, 400); }
                }
            case "/api/start": _dm.Start(); return HttpResponseInfo.Json(new { ok = true });
            case "/api/stop": _dm.Stop(); return HttpResponseInfo.Json(new { ok = true });
        }
        await Task.CompletedTask;
        return HttpResponseInfo.Json(new { error = "not found" }, 404);
    }

    public void Dispose()
    {
        _cnl?.Dispose(); _api?.Dispose();
    }
}

/// <summary>Imports *.crawljob files dropped into watched folders (JDownloader "Folder Watch").</summary>
public sealed class FolderWatcher : IDisposable
{
    private readonly AppSettings _s;
    private readonly LinkGrabber _grabber;
    private readonly Timer _timer;
    private int _polling;

    public FolderWatcher(AppSettings s, LinkGrabber grabber)
    {
        _s = s; _grabber = grabber;
        _timer = new Timer(_ => { _ = PollAsync(); }, null, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5));
    }

    public async Task<int> PollAsync()
    {
        if (!_s.WatchFoldersEnabled || Interlocked.Exchange(ref _polling, 1) == 1) return 0;
        int handled = 0;
        try
        {
            foreach (var folder in _s.WatchFolders.ToArray())
            {
                if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder)) continue;
                string[] files;
                try { files = Directory.GetFiles(folder, "*.crawljob"); } catch { continue; }
                foreach (var f in files)
                {
                    try
                    {
                        var text = File.ReadAllText(f);
                        var reqs = LinkImport.ParseCrawlJob(text);
                        File.Move(f, f + ".added", true);
                        foreach (var r in reqs) { _ = _grabber.AddAsync(r); }
                        handled++;
                    }
                    catch (IOException) { /* still being written */ }
                    catch (Exception ex) { Log.Warn($"Could not import {f}: {ex.Message}"); try { File.Move(f, f + ".failed", true); } catch { } }
                }
            }
        }
        finally { Interlocked.Exchange(ref _polling, 0); }
        return handled;
    }

    public void Dispose() => _timer.Dispose();
}
