using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace Fetchly.Core;

/// <summary>
/// Multi-connection HTTP(S) downloader. The file is split into ranges that are fetched in parallel;
/// when a connection finishes it "steals" the back half of the slowest remaining range so all
/// connections stay busy until the very end. Progress is persisted so downloads survive restarts.
/// </summary>
public sealed class HttpDownloadJob : DownloadJob
{
    private const int BufferSize = 128 * 1024;

    private sealed class Seg
    {
        public readonly object Lock = new();
        public long Start;
        public long End;        // inclusive; long.MaxValue = unknown length
        public long Next;       // first byte not yet reserved for writing
        public long Written;    // first byte not yet safely on disk
    }

    private sealed class StateFile
    {
        public int V { get; set; } = 1;
        public string Url { get; set; } = "";
        public string TargetPath { get; set; } = "";
        public long Total { get; set; }
        public string? ETag { get; set; }
        public string? LastModified { get; set; }
        public List<long[]> Segs { get; set; } = new();
    }

    private readonly List<Seg> _segs = new();
    private readonly object _segLock = new();
    private readonly ConcurrentQueue<Seg> _pending = new();

    private long _bytes;
    private int _conns;
    private Uri _uri = null!;
    private string _target = "", _part = "", _statePath = "";
    private SafeFileHandle? _handle;
    private long _total = -1;
    private bool _rangeMode;
    private string? _etag, _lastModified;
    private int _minSplit;
    private Exception? _firstError;
    private long _lastSavedBytes = -1;

    public HttpDownloadJob(JobContext ctx) : base(ctx) { }

    public override long BytesDone => Interlocked.Read(ref _bytes);
    public override int ActiveConnections => Volatile.Read(ref _conns);

    public override SegmentInfo[] GetSegments()
    {
        lock (_segLock)
        {
            return _segs.Select(s =>
            {
                lock (s.Lock) return new SegmentInfo { Start = s.Start, End = s.End, Written = s.Written };
            }).ToArray();
        }
    }

    // ------------------------------------------------------------------ entry

    public override async Task<JobResult> RunAsync(CancellationToken ct)
    {
        try
        {
            if (!Uri.TryCreate(Item.Url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
                throw new FatalJobException("Unsupported or invalid URL");
            _uri = uri;
            try { Directory.CreateDirectory(Ctx.Folder); }
            catch (Exception ex) { throw new FatalJobException("Cannot create folder: " + ex.Message, ex); }

            bool forceSingle = false;
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    return await RunOnce(forceSingle, ct).ConfigureAwait(false);
                }
                catch (RangeUnsupportedException) when (!forceSingle)
                {
                    Log.Info($"[{Item.DisplayName}] server ignores Range requests – falling back to a single connection");
                    forceSingle = true;
                    ResetFiles();
                }
                catch (ServerChangedException ex) when (attempt < 3)
                {
                    Log.Warn($"[{Item.DisplayName}] {ex.Message} – restarting download");
                    ResetFiles();
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return new JobResult(JobOutcome.Stopped);
        }
        catch (FatalJobException f)
        {
            return new JobResult(f.Offline ? JobOutcome.Offline : JobOutcome.Failed, f.Message, false);
        }
        catch (ServerChangedException s)
        {
            return new JobResult(JobOutcome.Failed, s.Message, true);
        }
        catch (RangeUnsupportedException)
        {
            return new JobResult(JobOutcome.Failed, "Server does not support ranges", true);
        }
        catch (Exception ex)
        {
            bool retry = IsRetryable(ex);
            if (!retry) Log.Error($"[{Item.DisplayName}] failed", ex);
            return new JobResult(JobOutcome.Failed, Describe(ex), retry);
        }
    }

    private void ResetFiles()
    {
        CloseHandle();
        lock (_segLock) { _segs.Clear(); }
        while (_pending.TryDequeue(out _)) { }
        Interlocked.Exchange(ref _bytes, 0);
        _lastSavedBytes = -1;
        if (!string.IsNullOrEmpty(_part)) { TryDelete(_part); TryDelete(_statePath); }
    }

    private static void TryDelete(string p) { try { if (File.Exists(p)) File.Delete(p); } catch { } }

    private void CloseHandle()
    {
        var h = Interlocked.Exchange(ref _handle, null);
        try { h?.Dispose(); } catch { }
    }

    // ------------------------------------------------------------------ one attempt

    private async Task<JobResult> RunOnce(bool forceSingle, CancellationToken ct)
    {
        var item = Item;
        _firstError = null;
        Interlocked.Exchange(ref _bytes, 0);
        lock (_segLock) _segs.Clear();
        while (_pending.TryDequeue(out _)) { }

        _minSplit = (int)Math.Clamp(Ctx.MinSegmentSize, 64 * 1024, int.MaxValue / 2);
        item.Detail = null;

        // ---- try to resume ----
        bool resumed = false;
        ProbeResult? probe = null;
        StateFile? state = null;
        if (!string.IsNullOrEmpty(item.TargetPath))
        {
            _target = item.TargetPath!;
            _part = PartPath(_target);
            _statePath = StatePath(_target);
            state = LoadState();
            if (state == null) ResetFiles();      // orphaned/invalid partial data: start clean (also frees the name)
        }

        var timeout = Ctx.ConnectTimeout + Ctx.ReadTimeout;
        if (state != null && !forceSingle)
        {
            probe = await HttpProber.ProbeAsync(Ctx.Http.Download, _uri, Ctx.Request, timeout, ct).ConfigureAwait(false);
            ThrowIfProbeFailed(probe);
            bool same = (state.Total <= 0 || probe.Length < 0 || probe.Length == state.Total)
                        && (state.ETag == null || probe.ETag == null || state.ETag == probe.ETag)
                        && (state.LastModified == null || probe.LastModified == null || state.LastModified == probe.LastModified);
            // a reply without range support is probably a hiccup (CDN edge, rate limit): keep the partial data and retry later
            if (same && !probe.AcceptsRanges) throw new HttpRequestException("Server did not confirm range support; will retry and keep the partial download");
            if (!same)
            {
                Log.Info($"[{item.DisplayName}] remote file changed since last attempt – restarting");
                state = null;
                ResetFiles();
            }
            else resumed = true;
        }
        else if (state != null) { state = null; ResetFiles(); }

        if (!resumed)
        {
            probe ??= await HttpProber.ProbeAsync(Ctx.Http.Download, _uri, Ctx.Request, timeout, ct).ConfigureAwait(false);
            ThrowIfProbeFailed(probe);

            // name & location (only chosen once; reused for resumes)
            var desired = !string.IsNullOrWhiteSpace(item.FileName) ? item.FileName! : probe.FileName ?? FileNameUtil.FromUri(_uri);
            var target = ChooseTargetPath(desired);
            if (target == null) return new JobResult(JobOutcome.Skipped, "file already exists");
            _target = target; _part = PartPath(target); _statePath = StatePath(target);
            item.TargetPath = target;
            item.FileName = Path.GetFileName(target);
            _total = probe.Length;
            _rangeMode = probe.AcceptsRanges && _total > 0 && !forceSingle;
            _etag = probe.ETag; _lastModified = probe.LastModified;
            item.ContentType = probe.ContentType;
        }
        else
        {
            _total = state!.Total;
            _rangeMode = true;
            _etag = state.ETag; _lastModified = state.LastModified;
        }

        item.TotalSize = _total >= 0 ? _total : -1;
        item.ResumeSupported = _rangeMode;

        // ---- free space ----
        if (_total > 0)
        {
            long alreadyHave = resumed ? state!.Segs.Sum(s => Math.Max(0, s[2] - s[0])) : 0;
            CheckDiskSpace(_total - alreadyHave);
        }

        // ---- segments ----
        if (resumed)
        {
            foreach (var a in state!.Segs)
            {
                var seg = new Seg { Start = a[0], End = a[1], Written = a[2], Next = a[2] };
                _segs.Add(seg);
                if (seg.Written <= seg.End) _pending.Enqueue(seg);
            }
            Interlocked.Exchange(ref _bytes, _segs.Sum(s => Math.Min(s.Written, s.End + 1) - s.Start));
        }
        else if (_total != 0)
        {
            PlanFreshSegments();
        }

        // ---- file ----
        try
        {
            _handle = File.OpenHandle(_part, resumed ? FileMode.Open : FileMode.Create, FileAccess.ReadWrite, FileShare.Read, FileOptions.Asynchronous);
            if (resumed && RandomAccess.GetLength(_handle) < _total)
            {
                CloseHandle(); ResetFiles();
                throw new ServerChangedException("Partial file is missing data");
            }
            if (!resumed && _total > 0) RandomAccess.SetLength(_handle, _total);
        }
        catch (FileNotFoundException) when (resumed)
        {
            ResetFiles();
            throw new ServerChangedException("Partial file disappeared");
        }
        catch (UnauthorizedAccessException ex) { throw new FatalJobException("Access denied writing " + _part, ex); }
        catch (IOException ex) when (!(ex is HttpStatusException)) { throw new FatalJobException("Cannot write file: " + ex.Message, ex); }

        bool finished = false;
        try
        {
            item.State = DownloadState.Downloading;
            if (_total != 0) await RunWorkers(ct).ConfigureAwait(false);

            ct.ThrowIfCancellationRequested();
            if (_firstError != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(_firstError).Throw();

            // ---- verify ----
            if (_total > 0)
            {
                long got;
                lock (_segLock) got = _segs.Sum(s => { lock (s.Lock) return Math.Max(0, Math.Min(s.Written, s.End + 1) - s.Start); });
                if (got != _total) throw new IOException($"Incomplete download ({got} of {_total} bytes)");
            }
            else if (_total < 0)
            {
                long got = BytesDone;
                RandomAccess.SetLength(_handle!, got);
                _total = got;
                item.TotalSize = got;
            }

            RandomAccess.FlushToDisk(_handle!);
            CloseHandle();
            var finalPath = FinalizeFile(_part, _target);
            TryDelete(_statePath);
            if (Ctx.SetFileTime) SetTimestamp(finalPath, _lastModified);
            item.TargetPath = finalPath;
            item.FileName = Path.GetFileName(finalPath);
            finished = true;
            return new JobResult(JobOutcome.Completed);
        }
        finally
        {
            if (!finished)
            {
                try { SaveState(); } catch { }
                CloseHandle();
            }
        }
    }

    private void ThrowIfProbeFailed(ProbeResult p)
    {
        if (p.Ok) return;
        if (p.Gone) throw new FatalJobException(p.Error ?? "File not found", null, offline: true);
        if (p.Status is { } st)
        {
            int c = (int)st;
            if (c is 401 or 403 or 402 or 407 or 451 or 400 or 405 or 406 or 409 or 414) throw new FatalJobException(p.Error ?? $"HTTP {c}");
            throw new HttpStatusException(st, p.Error);
        }
        throw new HttpRequestException(p.Error ?? "Connection failed");
    }

    private void CheckDiskSpace(long needed)
    {
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(Ctx.Folder));
            if (string.IsNullOrEmpty(root) || root.StartsWith(@"\\")) return;
            var free = new DriveInfo(root).AvailableFreeSpace;
            if (needed > 0 && free < needed + 1024 * 1024)
                throw new FatalJobException($"Not enough disk space ({Fmt.Bytes(free)} free, {Fmt.Bytes(needed)} needed)");
        }
        catch (FatalJobException) { throw; }
        catch { /* unknown drive type – let the write fail if it must */ }
    }

    private void PlanFreshSegments()
    {
        int n = 1;
        if (_rangeMode && _total >= 2L * Ctx.MinSegmentSize)
            n = (int)Math.Max(1, Math.Min(Ctx.MaxConnections, _total / Ctx.MinSegmentSize));
        if (!_rangeMode || n == 1)
        {
            var one = new Seg { Start = 0, End = _total > 0 ? _total - 1 : long.MaxValue };
            _segs.Add(one); _pending.Enqueue(one);
            return;
        }
        long part = _total / n;
        for (int i = 0; i < n; i++)
        {
            long s = i * part;
            long e = i == n - 1 ? _total - 1 : s + part - 1;
            var seg = new Seg { Start = s, End = e, Next = s, Written = s };
            _segs.Add(seg); _pending.Enqueue(seg);
        }
    }

    // ------------------------------------------------------------------ workers

    private async Task RunWorkers(CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var token = linked.Token;

        int desired = _rangeMode ? Math.Max(1, Ctx.MaxConnections) : 1;
        // resumed/small jobs may have fewer segments than connections: split the biggest ones now
        while (_rangeMode && _pending.Count < desired)
        {
            var extra = TrySteal();
            if (extra == null) break;
            _pending.Enqueue(extra);
        }
        int workers = Math.Max(1, Math.Min(desired, _pending.Count));

        void Fail(Exception ex)
        {
            Interlocked.CompareExchange(ref _firstError, ex, null);
            try { linked.Cancel(); } catch { }
        }

        async Task Worker()
        {
            try
            {
                while (!token.IsCancellationRequested)
                {
                    if (!_pending.TryDequeue(out var seg)) seg = _rangeMode ? TrySteal() : null;
                    if (seg == null) return;
                    await ProcessSegment(seg, token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception ex) { Fail(ex); }
        }

        var saver = Task.Run(async () =>
        {
            try
            {
                while (!token.IsCancellationRequested)
                {
                    await Task.Delay(4000, token).ConfigureAwait(false);
                    SaveState();
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { Log.Warn("State save failed: " + ex.Message); }
        });

        var tasks = Enumerable.Range(0, workers).Select(_ => Task.Run(Worker)).ToArray();
        await Task.WhenAll(tasks).ConfigureAwait(false);
        linked.Cancel();
        await saver.ConfigureAwait(false);
    }

    /// <summary>Takes the back half of the largest remaining range (if it is big enough).</summary>
    private Seg? TrySteal()
    {
        lock (_segLock)
        {
            Seg? best = null;
            long bestRemaining = 0;
            foreach (var s in _segs)
            {
                lock (s.Lock)
                {
                    if (s.End == long.MaxValue) continue;
                    long rem = s.End - s.Next + 1;
                    if (rem > bestRemaining) { bestRemaining = rem; best = s; }
                }
            }
            if (best == null || bestRemaining < 2L * _minSplit) return null;
            lock (best.Lock)
            {
                long rem = best.End - best.Next + 1;
                if (rem < 2L * _minSplit) return null;
                long mid = best.Next + rem / 2;
                var thief = new Seg { Start = mid, End = best.End, Next = mid, Written = mid };
                best.End = mid - 1;
                _segs.Add(thief);
                return thief;
            }
        }
    }

    private async Task ProcessSegment(Seg s, CancellationToken token)
    {
        int attempt = 0;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            long startWritten;
            lock (s.Lock)
            {
                s.Next = s.Written;
                startWritten = s.Written;
                if (s.Written > s.End) return;
            }
            try
            {
                await DownloadRange(s, token).ConfigureAwait(false);
                lock (s.Lock)
                {
                    if (s.End == long.MaxValue) { s.End = s.Written - 1; return; }   // unknown length: EOF is the end
                    if (s.Written > s.End) return;
                }
                throw new IOException("Connection closed before all data was received");
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception ex) when (IsRetryable(ex))
            {
                bool progressed;
                lock (s.Lock) progressed = s.Written > startWritten;
                if (progressed) attempt = 0;
                if (++attempt > Ctx.MaxRetries) throw;
                Log.Debug($"[{Item.DisplayName}] segment {s.Start}-{s.End} retry {attempt}: {Describe(ex)}");
                if (!_rangeMode)
                {
                    lock (s.Lock) { s.Written = s.Start; s.Next = s.Start; }
                    Interlocked.Exchange(ref _bytes, 0);
                }
                var backoff = TimeSpan.FromMilliseconds(Math.Min(15000, 500 * Math.Pow(2, attempt - 1)));
                await Task.Delay(backoff, token).ConfigureAwait(false);
            }
        }
    }

    private async Task DownloadRange(Seg s, CancellationToken token)
    {
        long start, end;
        lock (s.Lock) { start = s.Written; end = s.End; }

        using var req = new HttpRequestMessage(HttpMethod.Get, _uri);
        Ctx.Request.Apply(req);
        req.Headers.TryAddWithoutValidation("Accept-Encoding", "identity");
        bool ifRange = false;
        if (_rangeMode)
        {
            req.Headers.Range = new RangeHeaderValue(start, end == long.MaxValue ? null : end);
            var validator = StrongETag(_etag) ?? _lastModified;
            if (!string.IsNullOrEmpty(validator)) { req.Headers.TryAddWithoutValidation("If-Range", validator); ifRange = true; }
        }

        HttpResponseMessage resp;
        using (var hdr = CancellationTokenSource.CreateLinkedTokenSource(token))
        {
            hdr.CancelAfter(Ctx.ConnectTimeout + Ctx.ReadTimeout);
            try { resp = await Ctx.Http.Download.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, hdr.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { throw new TimeoutException("Connection timed out"); }
        }

        using (resp)
        {
            int code = (int)resp.StatusCode;
            if (code == 206)
            {
                var cr = resp.Content.Headers.ContentRange;
                if (!_rangeMode) throw new IOException("Unexpected partial response");
                if (cr?.From != start) throw new IOException("Server returned a different range than requested");
                if (_total > 0 && cr.Length != null && cr.Length != _total) throw new ServerChangedException("File size changed on server");
            }
            else if (code == 200)
            {
                if (_rangeMode)
                {
                    bool singleWhole;
                    lock (_segLock) singleWhole = _segs.Count == 1;
                    if (!(singleWhole && start == 0 && s.Start == 0))
                        throw ifRange ? new ServerChangedException("Server sent the whole file instead of a range") : new RangeUnsupportedException();
                }
                var cl = resp.Content.Headers.ContentLength;
                if (_total > 0 && cl != null && cl != _total) throw new ServerChangedException("File size changed on server");
            }
            else if (code is 404 or 410) throw new FatalJobException($"HTTP {code} – file no longer available", null, offline: true);
            else if (code == 416) throw new IOException("Server rejected the requested range (HTTP 416)");
            else
            {
                var hse = new HttpStatusException(resp.StatusCode);
                if (!hse.IsTransient && code is >= 400 and < 500) throw new FatalJobException(code is 401 or 403 ? $"Access denied (HTTP {code})" : hse.Message, hse);
                throw hse;
            }

            using var stream = await resp.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(BufferSize);
            Interlocked.Increment(ref _conns);
            try
            {
                while (true)
                {
                    int n;
                    using (var rc = CancellationTokenSource.CreateLinkedTokenSource(token))
                    {
                        rc.CancelAfter(Ctx.ReadTimeout);
                        try { n = await stream.ReadAsync(buffer.AsMemory(0, BufferSize), rc.Token).ConfigureAwait(false); }
                        catch (OperationCanceledException) when (!token.IsCancellationRequested) { throw new TimeoutException("Read timed out"); }
                    }
                    if (n == 0) return;

                    if (Ctx.ItemLimiter != null) await Ctx.ItemLimiter.WaitAsync(n, token).ConfigureAwait(false);
                    await Ctx.GlobalLimiter.WaitAsync(n, token).ConfigureAwait(false);

                    int allowed;
                    long pos;
                    lock (s.Lock)
                    {
                        pos = s.Next;
                        long remaining = s.End == long.MaxValue ? n : s.End - pos + 1;
                        allowed = (int)Math.Min(n, Math.Max(0, remaining));
                        s.Next += allowed;
                    }
                    if (allowed <= 0) return;               // another connection took over this tail

                    try
                    {
                        await RandomAccess.WriteAsync(_handle!, buffer.AsMemory(0, allowed), pos, token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (UnauthorizedAccessException ex) { throw new FatalJobException("Access denied while writing file", ex); }
                    catch (IOException ex) { throw new FatalJobException("Disk write failed: " + ex.Message, ex); }

                    bool done;
                    lock (s.Lock) { s.Written = pos + allowed; done = s.Written > s.End; }
                    Interlocked.Add(ref _bytes, allowed);
                    if (done || allowed < n) return;
                }
            }
            finally
            {
                Interlocked.Decrement(ref _conns);
                System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
            }
        }
    }

    // ------------------------------------------------------------------ state file

    private static readonly JsonSerializerOptions StateJson = new() { WriteIndented = false };

    private void SaveState()
    {
        if (!_rangeMode || string.IsNullOrEmpty(_statePath)) return;
        var h = _handle;
        if (h == null || h.IsClosed) return;
        long now = BytesDone;
        if (now == _lastSavedBytes) return;
        var st = new StateFile { Url = Item.Url, TargetPath = _target, Total = _total, ETag = _etag, LastModified = _lastModified };
        lock (_segLock)
        {
            foreach (var s in _segs)
                lock (s.Lock) st.Segs.Add(new[] { s.Start, s.End, s.Written });
        }
        // snapshot first, flush second: everything recorded above was written before the flush started, so it is on disk
        try { RandomAccess.FlushToDisk(h); } catch { return; }
        var tmp = _statePath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(st, StateJson));
        File.Move(tmp, _statePath, true);
        _lastSavedBytes = now;
    }

    private StateFile? LoadState()
    {
        try
        {
            if (!File.Exists(_statePath) || !File.Exists(_part)) return null;
            var st = JsonSerializer.Deserialize<StateFile>(File.ReadAllText(_statePath), StateJson);
            if (st == null || st.V != 1 || st.Url != Item.Url || !string.Equals(st.TargetPath, _target, StringComparison.OrdinalIgnoreCase)) return null;
            if (st.Total <= 0 || st.Segs.Count == 0) return null;
            foreach (var a in st.Segs)
            {
                if (a.Length != 3 || a[0] < 0 || a[1] >= st.Total || a[1] < a[0] || a[2] < a[0] || a[2] > a[1] + 1) return null;
            }
            // segments must tile the file exactly
            var ordered = st.Segs.OrderBy(a => a[0]).ToList();
            long expect = 0;
            foreach (var a in ordered) { if (a[0] != expect) return null; expect = a[1] + 1; }
            if (expect != st.Total) return null;
            if (new FileInfo(_part).Length < st.Total) return null;
            return st;
        }
        catch { return null; }
    }
}
