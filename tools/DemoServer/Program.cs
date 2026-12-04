// Tiny local file server for trying Fetchly without touching the internet.
//   http://127.0.0.1:8099/gen/<name>?mb=100&kbps=4096   -> generated file (range requests supported, optional per-connection throttle)
//   http://127.0.0.1:8099/page                          -> an HTML page that links to a few generated files
using System.Net;
using System.Text;

int port = args.Length > 0 ? int.Parse(args[0]) : 8099;
var l = new HttpListener();
l.Prefixes.Add($"http://127.0.0.1:{port}/");
l.Start();
Console.WriteLine($"Demo server on http://127.0.0.1:{port}  (Ctrl+C to stop)");
while (true)
{
    var ctx = await l.GetContextAsync();
    _ = Task.Run(() => Handle(ctx));
}

static byte At(long i) => (byte)((i * 31 + (i >> 8) * 17 + 7) & 0xFF);

static async Task Handle(HttpListenerContext ctx)
{
    var req = ctx.Request; var resp = ctx.Response;
    try
    {
        var path = req.Url!.AbsolutePath;
        if (path == "/page")
        {
            var html = "<html><head><title>Demo page</title></head><body>" +
                       "<a href=\"/gen/ubuntu-24.04.iso?mb=300&kbps=6000\">ISO</a> <a href=\"/gen/holiday-video.mp4?mb=80&kbps=4000\">video</a> " +
                       "<a href=\"/gen/report.pdf?mb=4\">pdf</a> <a href=\"/gen/photos.zip?mb=40&kbps=3000\">zip</a></body></html>";
            var b = Encoding.UTF8.GetBytes(html);
            resp.ContentType = "text/html; charset=utf-8"; resp.ContentLength64 = b.Length;
            await resp.OutputStream.WriteAsync(b); resp.Close(); return;
        }
        if (!path.StartsWith("/gen/")) { resp.StatusCode = 404; resp.Close(); return; }
        long total = long.Parse(req.QueryString["mb"] ?? "10") * 1024 * 1024;
        int kbps = int.Parse(req.QueryString["kbps"] ?? "0");
        long start = 0, end = total - 1; bool partial = false;
        var rh = req.Headers["Range"];
        if (rh != null && rh.StartsWith("bytes="))
        {
            var p = rh[6..].Split('-');
            start = long.Parse(p[0]);
            if (p.Length > 1 && p[1].Length > 0) end = Math.Min(long.Parse(p[1]), total - 1);
            partial = true;
        }
        resp.Headers["Accept-Ranges"] = "bytes";
        resp.ContentType = "application/octet-stream";
        if (partial) { resp.StatusCode = 206; resp.Headers["Content-Range"] = $"bytes {start}-{end}/{total}"; }
        resp.ContentLength64 = end - start + 1;
        var buf = new byte[16 * 1024]; long sent = 0, count = end - start + 1;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (sent < count)
        {
            int n = (int)Math.Min(buf.Length, count - sent);
            for (int i = 0; i < n; i++) buf[i] = At(start + sent + i);
            await resp.OutputStream.WriteAsync(buf.AsMemory(0, n));
            sent += n;
            if (kbps > 0) { var due = TimeSpan.FromSeconds(sent / (kbps * 1024.0)) - sw.Elapsed; if (due > TimeSpan.Zero) await Task.Delay(due); }
        }
        resp.Close();
    }
    catch { try { resp.Abort(); } catch { } }
}
