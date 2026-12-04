using System.Collections.Concurrent;
using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Fetchly.Core;

public sealed class HlsKey
{
    public string Method { get; init; } = "NONE";
    public Uri? KeyUri { get; init; }
    public byte[]? Iv { get; init; }
}

public sealed class HlsSegment
{
    public required Uri Uri { get; init; }
    public long Sequence { get; init; }
    public HlsKey? Key { get; init; }
    public long? RangeLength { get; init; }
    public long? RangeOffset { get; init; }
}

public sealed class HlsVariant
{
    public required Uri Uri { get; init; }
    public long Bandwidth { get; init; }
    public string? Resolution { get; init; }
}

public sealed class HlsMedia
{
    public List<HlsSegment> Segments { get; } = new();
    public HlsSegment? Map { get; set; }
    public bool Ended { get; set; }
    public bool UnsupportedEncryption { get; set; }
}

/// <summary>Minimal but strict-enough m3u8 parser (master + media playlists, AES-128, byte ranges, fMP4 maps).</summary>
public static class HlsParser
{
    private static readonly Regex AttrRx = new("([A-Za-z0-9-]+)=(\"[^\"]*\"|[^,]*)", RegexOptions.Compiled);

    public static Dictionary<string, string> ParseAttrs(string s)
    {
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match m in AttrRx.Matches(s)) d[m.Groups[1].Value] = m.Groups[2].Value.Trim('"');
        return d;
    }

    public static bool IsMaster(string text) => text.Contains("#EXT-X-STREAM-INF", StringComparison.Ordinal);

    public static List<HlsVariant> ParseMaster(string text, Uri baseUri)
    {
        var res = new List<HlsVariant>();
        var lines = text.Split('\n').Select(l => l.Trim()).ToArray();
        for (int i = 0; i < lines.Length; i++)
        {
            if (!lines[i].StartsWith("#EXT-X-STREAM-INF:", StringComparison.Ordinal)) continue;
            var attrs = ParseAttrs(lines[i]["#EXT-X-STREAM-INF:".Length..]);
            int j = i + 1;
            while (j < lines.Length && (lines[j].Length == 0 || lines[j].StartsWith('#'))) j++;
            if (j >= lines.Length) break;
            long bw = 0;
            if (attrs.TryGetValue("BANDWIDTH", out var b)) long.TryParse(b, out bw);
            if (Uri.TryCreate(baseUri, lines[j], out var u))
                res.Add(new HlsVariant { Uri = u, Bandwidth = bw, Resolution = attrs.GetValueOrDefault("RESOLUTION") });
            i = j;
        }
        return res;
    }

    public static HlsMedia ParseMedia(string text, Uri baseUri)
    {
        var media = new HlsMedia();
        long seq = 0;
        HlsKey? key = null;
        long? pendingLen = null, pendingOff = null;
        long lastEnd = 0;

        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0) continue;
            if (line.StartsWith('#'))
            {
                if (line.StartsWith("#EXT-X-MEDIA-SEQUENCE:", StringComparison.Ordinal))
                    long.TryParse(line["#EXT-X-MEDIA-SEQUENCE:".Length..].Trim(), out seq);
                else if (line.StartsWith("#EXT-X-KEY:", StringComparison.Ordinal))
                {
                    var a = ParseAttrs(line["#EXT-X-KEY:".Length..]);
                    var method = a.GetValueOrDefault("METHOD", "NONE").ToUpperInvariant();
                    if (method == "NONE") key = null;
                    else if (method == "AES-128")
                    {
                        Uri? ku = null;
                        if (a.TryGetValue("URI", out var kuri)) Uri.TryCreate(baseUri, kuri, out ku);
                        byte[]? iv = null;
                        if (a.TryGetValue("IV", out var ivs)) iv = ParseIv(ivs);
                        key = new HlsKey { Method = method, KeyUri = ku, Iv = iv };
                    }
                    else { media.UnsupportedEncryption = true; key = null; }
                }
                else if (line.StartsWith("#EXT-X-MAP:", StringComparison.Ordinal))
                {
                    var a = ParseAttrs(line["#EXT-X-MAP:".Length..]);
                    if (a.TryGetValue("URI", out var mu) && Uri.TryCreate(baseUri, mu, out var mapUri))
                    {
                        long? len = null, off = null;
                        if (a.TryGetValue("BYTERANGE", out var br)) ParseRange(br, 0, out len, out off);
                        media.Map = new HlsSegment { Uri = mapUri, Sequence = -1, RangeLength = len, RangeOffset = off };
                    }
                }
                else if (line.StartsWith("#EXT-X-BYTERANGE:", StringComparison.Ordinal))
                {
                    ParseRange(line["#EXT-X-BYTERANGE:".Length..], lastEnd, out pendingLen, out pendingOff);
                }
                else if (line.StartsWith("#EXT-X-ENDLIST", StringComparison.Ordinal)) media.Ended = true;
                continue;
            }
            if (!Uri.TryCreate(baseUri, line, out var su)) continue;
            media.Segments.Add(new HlsSegment
            {
                Uri = su, Sequence = seq++, Key = key, RangeLength = pendingLen, RangeOffset = pendingOff
            });
            if (pendingLen != null) lastEnd = (pendingOff ?? 0) + pendingLen.Value; else lastEnd = 0;
            pendingLen = pendingOff = null;
        }
        return media;
    }

    private static void ParseRange(string s, long defaultOffset, out long? len, out long? off)
    {
        len = off = null;
        var parts = s.Trim().Trim('"').Split('@');
        if (long.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var l))
        {
            len = l;
            off = parts.Length > 1 && long.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var o) ? o : defaultOffset;
        }
    }

    public static byte[]? ParseIv(string s)
    {
        s = s.Trim();
        if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) s = s[2..];
        if (s.Length == 0 || s.Length % 2 != 0 || s.Length > 32) return null;
        try
        {
            var raw = Convert.FromHexString(s);
            var iv = new byte[16];
            Buffer.BlockCopy(raw, 0, iv, 16 - raw.Length, raw.Length);
            return iv;
        }
        catch (FormatException) { return null; }
    }
}

/// <summary>Downloads a VOD HLS playlist and concatenates the segments into a single .ts (or .mp4 for fMP4).</summary>
public sealed class HlsDownloadJob : DownloadJob
{
    private sealed class State
    {
        public string Url { get; set; } = "";
        public string Target { get; set; } = "";
        public int NextIndex { get; set; }
        public long Offset { get; set; }
        public int Count { get; set; }
    }

    private long _bytes;
    private int _conns, _done, _count;

    public HlsDownloadJob(JobContext ctx) : base(ctx) { }
    public override long BytesDone => Interlocked.Read(ref _bytes);
    public override int ActiveConnections => Volatile.Read(ref _conns);
    public override SegmentInfo[] GetSegments()
        => _count == 0 ? Array.Empty<SegmentInfo>() : new[] { new SegmentInfo { Start = 0, End = _count - 1, Written = Volatile.Read(ref _done) } };

    public override async Task<JobResult> RunAsync(CancellationToken ct)
    {
        try
        {
            return await RunInner(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return new JobResult(JobOutcome.Stopped); }
        catch (FatalJobException f) { return new JobResult(f.Offline ? JobOutcome.Offline : JobOutcome.Failed, f.Message); }
        catch (Exception ex)
        {
            bool retry = IsRetryable(ex);
            if (!retry) Log.Error($"[{Item.DisplayName}] HLS failed", ex);
            return new JobResult(JobOutcome.Failed, Describe(ex), retry);
        }
    }

    private async Task<string> FetchText(Uri uri, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(Ctx.ConnectTimeout + Ctx.ReadTimeout);
        using var req = new HttpRequestMessage(HttpMethod.Get, uri);
        Ctx.Request.ForTarget(new Uri(Item.Url), uri).Apply(req);
        try
        {
            using var resp = await Ctx.Http.Web.SendAsync(req, HttpCompletionOption.ResponseContentRead, cts.Token).ConfigureAwait(false);
            int code = (int)resp.StatusCode;
            if (code is 404 or 410) throw new FatalJobException($"HTTP {code} – playlist not found", null, true);
            if (code >= 400)
            {
                var hse = new HttpStatusException(resp.StatusCode);
                if (!hse.IsTransient && code < 500) throw new FatalJobException(hse.Message, hse);
                throw hse;
            }
            return await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new TimeoutException("Connection timed out"); }
    }

    private async Task<JobResult> RunInner(CancellationToken ct)
    {
        var item = Item;
        if (!Uri.TryCreate(item.Url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            throw new FatalJobException("Unsupported or invalid URL");
        Directory.CreateDirectory(Ctx.Folder);

        item.Detail = null;
        var text = await FetchText(uri, ct).ConfigureAwait(false);
        if (!text.TrimStart().StartsWith("#EXTM3U", StringComparison.Ordinal)) throw new FatalJobException("Not a valid HLS playlist");
        var mediaUri = uri;
        if (HlsParser.IsMaster(text))
        {
            var variants = HlsParser.ParseMaster(text, uri);
            if (variants.Count == 0) throw new FatalJobException("Playlist has no variants");
            var best = variants.OrderByDescending(v => v.Bandwidth).First();
            mediaUri = best.Uri;
            Log.Info($"[{item.DisplayName}] HLS variant: {best.Resolution ?? "?"} @ {best.Bandwidth / 1000} kbit/s");
            text = await FetchText(mediaUri, ct).ConfigureAwait(false);
        }
        var media = HlsParser.ParseMedia(text, mediaUri);
        if (media.UnsupportedEncryption) throw new FatalJobException("Unsupported HLS encryption (SAMPLE-AES / DRM)");
        if (!media.Ended) throw new FatalJobException("Live streams are not supported");
        if (media.Segments.Count == 0) throw new FatalJobException("Playlist contains no segments");
        var segs = media.Segments;
        _count = segs.Count;

        // ----- target / resume -----
        bool fmp4 = media.Map != null || segs[0].Uri.AbsolutePath.EndsWith(".m4s", StringComparison.OrdinalIgnoreCase) || segs[0].Uri.AbsolutePath.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase);
        string ext = fmp4 ? ".mp4" : ".ts";
        State? st = null;
        string target, part, statePath;
        if (!string.IsNullOrEmpty(item.TargetPath))
        {
            target = item.TargetPath!; part = PartPath(target); statePath = StatePath(target);
            st = LoadState(statePath, part, item.Url, target, segs.Count);
            if (st == null) { TryDelete(part); TryDelete(statePath); }
        }
        else { target = ""; part = ""; statePath = ""; }

        if (st == null)
        {
            var desired = !string.IsNullOrWhiteSpace(item.FileName) ? item.FileName! : FileNameUtil.FromUri(uri);
            desired = Path.GetFileNameWithoutExtension(desired) + ext;
            var chosen = ChooseTargetPath(desired);
            if (chosen == null) return new JobResult(JobOutcome.Skipped, "file already exists");
            target = chosen; part = PartPath(target); statePath = StatePath(target);
            item.TargetPath = target;
            item.FileName = Path.GetFileName(target);
            st = new State { Url = item.Url, Target = target, Count = segs.Count };
        }
        item.Kind = DownloadKind.Hls;
        item.ResumeSupported = true;
        item.SizeEstimated = true;
        item.TotalSize = -1;
        Volatile.Write(ref _done, st.NextIndex);
        Interlocked.Exchange(ref _bytes, st.Offset);

        FileStream fs;
        try
        {
            fs = new FileStream(part, st.NextIndex > 0 ? FileMode.Open : FileMode.Create, FileAccess.Write, FileShare.Read, 64 * 1024, FileOptions.Asynchronous);
            if (st.NextIndex > 0) { fs.SetLength(st.Offset); fs.Seek(st.Offset, SeekOrigin.Begin); }
        }
        catch (UnauthorizedAccessException ex) { throw new FatalJobException("Access denied writing " + part, ex); }
        catch (IOException ex) { throw new FatalJobException("Cannot write file: " + ex.Message, ex); }

        bool finished = false;
        var keyCache = new ConcurrentDictionary<string, Task<byte[]>>();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var token = linked.Token;
        var inflight = new Queue<(int idx, Task<byte[]> task)>();
        try
        {
            item.State = DownloadState.Downloading;
            if (media.Map != null && st.NextIndex == 0)
            {
                var init = await DownloadSegment(media.Map, keyCache, token).ConfigureAwait(false);
                await WriteAsync(fs, init, token).ConfigureAwait(false);
                st.Offset = fs.Position;
                Interlocked.Exchange(ref _bytes, st.Offset);
            }

            int window = Math.Max(1, Ctx.MaxConnections);
            int next = st.NextIndex;
            long lastSave = Environment.TickCount64;
            while (next < segs.Count || inflight.Count > 0)
            {
                while (next < segs.Count && inflight.Count < window)
                {
                    int idx = next++;
                    inflight.Enqueue((idx, DownloadSegment(segs[idx], keyCache, token)));
                }
                var (i, t) = inflight.Dequeue();
                var data = await t.ConfigureAwait(false);
                await WriteAsync(fs, data, token).ConfigureAwait(false);
                st.NextIndex = i + 1;
                st.Offset = fs.Position;
                Interlocked.Exchange(ref _bytes, st.Offset);
                Volatile.Write(ref _done, st.NextIndex);
                item.TotalSize = (long)((double)st.Offset / st.NextIndex * segs.Count);

                if (Environment.TickCount64 - lastSave > 4000)
                {
                    await fs.FlushAsync(token).ConfigureAwait(false);
                    SaveState(statePath, st);
                    lastSave = Environment.TickCount64;
                }
            }

            await fs.FlushAsync(token).ConfigureAwait(false);
            fs.Flush(true);
            await fs.DisposeAsync().ConfigureAwait(false);
            var finalPath = FinalizeFile(part, target);
            TryDelete(statePath);
            item.TargetPath = finalPath;
            item.FileName = Path.GetFileName(finalPath);
            item.TotalSize = st.Offset;
            item.SizeEstimated = false;
            finished = true;
            return new JobResult(JobOutcome.Completed);
        }
        finally
        {
            if (!finished)
            {
                try { linked.Cancel(); } catch { }
                foreach (var (_, t) in inflight) { try { await t.ConfigureAwait(false); } catch { } }
                try { await fs.FlushAsync().ConfigureAwait(false); SaveState(statePath, st); } catch { }
                try { await fs.DisposeAsync().ConfigureAwait(false); } catch { }
            }
        }
    }

    private static async Task WriteAsync(FileStream fs, byte[] data, CancellationToken ct)
    {
        try { await fs.WriteAsync(data, ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { throw; }
        catch (UnauthorizedAccessException ex) { throw new FatalJobException("Access denied while writing file", ex); }
        catch (IOException ex) { throw new FatalJobException("Disk write failed: " + ex.Message, ex); }
    }

    private async Task<byte[]> DownloadSegment(HlsSegment seg, ConcurrentDictionary<string, Task<byte[]>> keyCache, CancellationToken ct)
    {
        int attempt = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                Interlocked.Increment(ref _conns);
                try
                {
                    var data = await FetchBytes(seg, ct).ConfigureAwait(false);
                    if (seg.Key is { Method: "AES-128" } k)
                    {
                        if (k.KeyUri == null) throw new FatalJobException("HLS key URI missing");
                        var keyTask = keyCache.GetOrAdd(k.KeyUri.AbsoluteUri, _ => FetchKey(k.KeyUri, ct));
                        byte[] key;
                        try { key = await keyTask.ConfigureAwait(false); }
                        catch { keyCache.TryRemove(k.KeyUri.AbsoluteUri, out _); throw; }     // do not cache a failure
                        data = Decrypt(data, key, k.Iv ?? SequenceIv(seg.Sequence));
                    }
                    return data;
                }
                finally { Interlocked.Decrement(ref _conns); }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) when (IsRetryable(ex))
            {
                if (++attempt > Ctx.MaxRetries) throw;
                await Task.Delay(TimeSpan.FromMilliseconds(Math.Min(10000, 500 * Math.Pow(2, attempt - 1))), ct).ConfigureAwait(false);
            }
        }
    }

    private async Task<byte[]> FetchKey(Uri uri, CancellationToken ct)
    {
        var s = new HlsSegment { Uri = uri, Sequence = -1 };
        var k = await FetchBytes(s, ct).ConfigureAwait(false);
        if (k.Length != 16) throw new FatalJobException("Invalid HLS key length");
        return k;
    }

    private async Task<byte[]> FetchBytes(HlsSegment seg, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, seg.Uri);
        Ctx.Request.ForTarget(new Uri(Item.Url), seg.Uri).Apply(req);
        req.Headers.TryAddWithoutValidation("Accept-Encoding", "identity");
        if (seg.RangeLength != null)
        {
            long from = seg.RangeOffset ?? 0;
            req.Headers.Range = new RangeHeaderValue(from, from + seg.RangeLength.Value - 1);
        }
        using var hdr = CancellationTokenSource.CreateLinkedTokenSource(ct);
        hdr.CancelAfter(Ctx.ConnectTimeout + Ctx.ReadTimeout);
        HttpResponseMessage resp;
        try { resp = await Ctx.Http.Download.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, hdr.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new TimeoutException("Connection timed out"); }
        using (resp)
        {
            int code = (int)resp.StatusCode;
            if (code is 404 or 410) throw new FatalJobException($"HTTP {code} – segment not found", null, true);
            if (seg.RangeLength != null && code == 200) throw new FatalJobException("Server ignored the byte range of an HLS segment");
            if (code >= 400)
            {
                var hse = new HttpStatusException(resp.StatusCode);
                if (!hse.IsTransient && code < 500) throw new FatalJobException(hse.Message, hse);
                throw hse;
            }
            using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            var ms = new MemoryStream(resp.Content.Headers.ContentLength is > 0 and < 64 * 1024 * 1024 ? (int)resp.Content.Headers.ContentLength.Value : 256 * 1024);
            var buf = System.Buffers.ArrayPool<byte>.Shared.Rent(64 * 1024);
            try
            {
                while (true)
                {
                    int n;
                    using (var rc = CancellationTokenSource.CreateLinkedTokenSource(ct))
                    {
                        rc.CancelAfter(Ctx.ReadTimeout);
                        try { n = await stream.ReadAsync(buf.AsMemory(), rc.Token).ConfigureAwait(false); }
                        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new TimeoutException("Read timed out"); }
                    }
                    if (n == 0) break;
                    if (Ctx.ItemLimiter != null) await Ctx.ItemLimiter.WaitAsync(n, ct).ConfigureAwait(false);
                    await Ctx.GlobalLimiter.WaitAsync(n, ct).ConfigureAwait(false);
                    ms.Write(buf, 0, n);
                }
            }
            finally { System.Buffers.ArrayPool<byte>.Shared.Return(buf); }
            return ms.ToArray();
        }
    }

    public static byte[] SequenceIv(long seq)
    {
        var iv = new byte[16];
        for (int i = 0; i < 8; i++) iv[15 - i] = (byte)(seq >> (8 * i));
        return iv;
    }

    public static byte[] Decrypt(byte[] data, byte[] key, byte[] iv)
    {
        using var aes = Aes.Create();
        aes.Mode = CipherMode.CBC;
        aes.Padding = PaddingMode.PKCS7;
        aes.Key = key;
        aes.IV = iv;
        using var dec = aes.CreateDecryptor();
        return dec.TransformFinalBlock(data, 0, data.Length);
    }

    private static void TryDelete(string p) { try { if (p.Length > 0 && File.Exists(p)) File.Delete(p); } catch { } }

    private static void SaveState(string path, State st)
    {
        if (string.IsNullOrEmpty(path)) return;
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(st));
        File.Move(tmp, path, true);
    }

    private static State? LoadState(string statePath, string part, string url, string target, int count)
    {
        try
        {
            if (!File.Exists(statePath) || !File.Exists(part)) return null;
            var st = JsonSerializer.Deserialize<State>(File.ReadAllText(statePath));
            if (st == null || st.Url != url || !string.Equals(st.Target, target, StringComparison.OrdinalIgnoreCase)) return null;
            if (st.Count != count || st.NextIndex < 0 || st.NextIndex > count || st.Offset < 0) return null;
            if (new FileInfo(part).Length < st.Offset) return null;
            return st;
        }
        catch { return null; }
    }
}
