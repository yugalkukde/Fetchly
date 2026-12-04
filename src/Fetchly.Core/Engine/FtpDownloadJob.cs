#pragma warning disable SYSLIB0014 // FtpWebRequest is the supported FTP client in .NET; it still works.
using System.Net;

namespace Fetchly.Core;

/// <summary>Single-connection FTP/FTPS download with resume (REST).</summary>
public sealed class FtpDownloadJob : DownloadJob
{
    private long _bytes;
    private int _conns;

    public FtpDownloadJob(JobContext ctx) : base(ctx) { }
    public override long BytesDone => Interlocked.Read(ref _bytes);
    public override int ActiveConnections => Volatile.Read(ref _conns);
    public override SegmentInfo[] GetSegments() => Array.Empty<SegmentInfo>();

    public override async Task<JobResult> RunAsync(CancellationToken ct)
    {
        try { return await RunInner(ct).ConfigureAwait(false); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return new JobResult(JobOutcome.Stopped); }
        catch (FatalJobException f) { return new JobResult(f.Offline ? JobOutcome.Offline : JobOutcome.Failed, f.Message); }
        catch (WebException we)
        {
            var (fatal, offline, msg) = Classify(we);
            return new JobResult(offline ? JobOutcome.Offline : JobOutcome.Failed, msg, !fatal);
        }
        catch (Exception ex)
        {
            bool retry = IsRetryable(ex);
            if (!retry) Log.Error($"[{Item.DisplayName}] FTP failed", ex);
            return new JobResult(JobOutcome.Failed, Describe(ex), retry);
        }
    }

    private static (bool fatal, bool offline, string msg) Classify(WebException we)
    {
        if (we.Response is FtpWebResponse r)
        {
            switch (r.StatusCode)
            {
                case FtpStatusCode.ActionNotTakenFileUnavailable: return (true, true, "File not found on server");
                case FtpStatusCode.NotLoggedIn: return (true, false, "Login failed");
                case FtpStatusCode.AccountNeeded: return (true, false, "Account required");
                default: return (false, false, r.StatusDescription?.Trim() ?? we.Message);
            }
        }
        return (false, false, we.Message);
    }

    private FtpWebRequest MakeRequest(Uri uri, string method)
    {
        var clean = new UriBuilder(uri) { UserName = "", Password = "", Scheme = "ftp" };
        if (clean.Port == -1 || (uri.Scheme == "ftps" && uri.IsDefaultPort)) clean.Port = 21;
        var req = (FtpWebRequest)WebRequest.Create(clean.Uri);
        req.Method = method;
        req.UsePassive = true;
        req.UseBinary = true;
        req.KeepAlive = false;
        req.Proxy = null;
        req.EnableSsl = uri.Scheme.Equals("ftps", StringComparison.OrdinalIgnoreCase);
        req.Timeout = (int)(Ctx.ConnectTimeout + Ctx.ReadTimeout).TotalMilliseconds;
        req.ReadWriteTimeout = (int)Ctx.ReadTimeout.TotalMilliseconds;

        string user = "anonymous", pass = "fetchly@localhost";
        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            var parts = uri.UserInfo.Split(':', 2);
            user = Uri.UnescapeDataString(parts[0]);
            pass = parts.Length > 1 ? Uri.UnescapeDataString(parts[1]) : "";
        }
        else if (!string.IsNullOrEmpty(Ctx.Request.User)) { user = Ctx.Request.User!; pass = Ctx.Request.Password ?? ""; }
        req.Credentials = new NetworkCredential(user, pass);
        return req;
    }

    private async Task<JobResult> RunInner(CancellationToken ct)
    {
        var item = Item;
        if (!Uri.TryCreate(item.Url, UriKind.Absolute, out var uri) || uri.Scheme is not ("ftp" or "ftps"))
            throw new FatalJobException("Invalid FTP URL");
        Directory.CreateDirectory(Ctx.Folder);
        item.Kind = DownloadKind.Ftp;
        item.Detail = null;

        // ---- size ----
        long size = -1;
        try
        {
            var sreq = MakeRequest(uri, WebRequestMethods.Ftp.GetFileSize);
            using var reg = ct.Register(() => { try { sreq.Abort(); } catch { } });
            using var sresp = (FtpWebResponse)await sreq.GetResponseAsync().ConfigureAwait(false);
            size = sresp.ContentLength;
        }
        catch (WebException we) when (we.Response is FtpWebResponse fr && fr.StatusCode != FtpStatusCode.ActionNotTakenFileUnavailable
                                      && fr.StatusCode != FtpStatusCode.NotLoggedIn)
        {
            size = -1;          // server doesn't support SIZE – continue without it
        }
        catch (WebException) when (ct.IsCancellationRequested) { throw new OperationCanceledException(ct); }

        // ---- target / resume ----
        string target, part;
        long offset = 0;
        if (!string.IsNullOrEmpty(item.TargetPath) && File.Exists(PartPath(item.TargetPath!)))
        {
            target = item.TargetPath!; part = PartPath(target);
            offset = new FileInfo(part).Length;
            if (size >= 0 && offset > size) { offset = 0; }       // stale
        }
        else
        {
            var desired = !string.IsNullOrWhiteSpace(item.FileName) ? item.FileName! : FileNameUtil.FromUri(uri);
            var chosen = ChooseTargetPath(desired);
            if (chosen == null) return new JobResult(JobOutcome.Skipped, "file already exists");
            target = chosen; part = PartPath(target);
            item.TargetPath = target;
            item.FileName = Path.GetFileName(target);
        }
        item.TotalSize = size;
        item.ResumeSupported = true;
        Interlocked.Exchange(ref _bytes, offset);

        if (size >= 0)
        {
            try
            {
                var root = Path.GetPathRoot(Path.GetFullPath(Ctx.Folder));
                if (!string.IsNullOrEmpty(root) && !root.StartsWith(@"\\") && new DriveInfo(root).AvailableFreeSpace < size - offset + 1024 * 1024)
                    throw new FatalJobException("Not enough disk space");
            }
            catch (FatalJobException) { throw; }
            catch { }
        }

        if (size < 0 || offset < size || size == 0)
        {
            var req = MakeRequest(uri, WebRequestMethods.Ftp.DownloadFile);
            if (offset > 0) req.ContentOffset = offset;
            using var reg = ct.Register(() => { try { req.Abort(); } catch { } });
            item.State = DownloadState.Connecting;
            FtpWebResponse resp;
            try { resp = (FtpWebResponse)await req.GetResponseAsync().ConfigureAwait(false); }
            catch (WebException) when (ct.IsCancellationRequested) { throw new OperationCanceledException(ct); }
            using (resp)
            {
                item.State = DownloadState.Downloading;
                using var stream = resp.GetResponseStream();
                FileStream fs;
                try
                {
                    fs = new FileStream(part, offset > 0 ? FileMode.OpenOrCreate : FileMode.Create, FileAccess.Write, FileShare.Read, 64 * 1024, FileOptions.Asynchronous);
                    fs.SetLength(offset);
                    fs.Seek(offset, SeekOrigin.Begin);
                }
                catch (UnauthorizedAccessException ex) { throw new FatalJobException("Access denied writing " + part, ex); }
                catch (IOException ex) { throw new FatalJobException("Cannot write file: " + ex.Message, ex); }

                await using (fs)
                {
                    var buf = new byte[64 * 1024];
                    Interlocked.Increment(ref _conns);
                    try
                    {
                        while (true)
                        {
                            int n;
                            try { n = await stream.ReadAsync(buf.AsMemory(), ct).ConfigureAwait(false); }
                            catch (WebException) when (ct.IsCancellationRequested) { throw new OperationCanceledException(ct); }
                            if (n == 0) break;
                            if (Ctx.ItemLimiter != null) await Ctx.ItemLimiter.WaitAsync(n, ct).ConfigureAwait(false);
                            await Ctx.GlobalLimiter.WaitAsync(n, ct).ConfigureAwait(false);
                            try { await fs.WriteAsync(buf.AsMemory(0, n), ct).ConfigureAwait(false); }
                            catch (OperationCanceledException) { throw; }
                            catch (IOException ex) { throw new FatalJobException("Disk write failed: " + ex.Message, ex); }
                            Interlocked.Add(ref _bytes, n);
                        }
                        await fs.FlushAsync(ct).ConfigureAwait(false);
                    }
                    finally { Interlocked.Decrement(ref _conns); }
                }
            }
        }

        long got = new FileInfo(part).Length;
        if (size >= 0 && got != size) throw new IOException($"Incomplete download ({got} of {size} bytes)");
        item.TotalSize = got;
        var final = FinalizeFile(part, target);
        item.TargetPath = final;
        item.FileName = Path.GetFileName(final);
        return new JobResult(JobOutcome.Completed);
    }
}
