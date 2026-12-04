using System.Net;
using System.Net.Sockets;

namespace Fetchly.Core;

public enum JobOutcome { Completed, Stopped, Failed, Offline, Skipped }

public sealed record JobResult(JobOutcome Outcome, string? Error = null, bool Retryable = false);

/// <summary>Everything a job needs, resolved by the manager.</summary>
public sealed class JobContext
{
    public required DownloadItem Item { get; init; }
    public required string Folder { get; init; }
    public required HttpClientProvider Http { get; init; }
    public required RequestContext Request { get; init; }
    public required RateLimiter GlobalLimiter { get; init; }
    public RateLimiter? ItemLimiter { get; init; }
    public int MaxConnections { get; init; } = 4;
    public long MinSegmentSize { get; init; } = 1024 * 1024;
    public int MaxRetries { get; init; } = 5;
    public TimeSpan ConnectTimeout { get; init; } = TimeSpan.FromSeconds(20);
    public TimeSpan ReadTimeout { get; init; } = TimeSpan.FromSeconds(30);
    public FileExistsPolicy ExistsPolicy { get; init; } = FileExistsPolicy.AutoRename;
    public bool SetFileTime { get; init; } = true;
    /// <summary>True when another list entry already claims this full path.</summary>
    public Func<string, bool>? IsPathReserved { get; init; }
    public AppSettings? Settings { get; init; }
    public TorrentService? Torrent { get; init; }
}

/// <summary>A running transfer for one link.</summary>
public abstract class DownloadJob
{
    protected JobContext Ctx { get; }
    public DownloadItem Item => Ctx.Item;

    protected DownloadJob(JobContext ctx) { Ctx = ctx; }

    public abstract long BytesDone { get; }
    public abstract int ActiveConnections { get; }
    public abstract SegmentInfo[] GetSegments();
    public abstract Task<JobResult> RunAsync(CancellationToken ct);

    // ---- helpers shared by all job kinds ----

    public static string PartPath(string target) => target + ".part";
    public static string StatePath(string target) => target + ".part.fstate";

    /// <summary>
    /// Picks the final path for a new download. Returns null when the file exists and the policy is Skip.
    /// </summary>
    private static readonly object TargetLock = new();

    /// <summary>
    /// Picks the target path and records it on the item in one atomic step, so two downloads that start at the same moment
    /// with the same file name can never choose the same path.
    /// </summary>
    protected string? ClaimTarget(string desiredName)
    {
        lock (TargetLock)
        {
            var p = ChooseTargetPath(desiredName);
            if (p != null) Item.TargetPath = p;
            return p;
        }
    }

    protected string? ChooseTargetPath(string desiredName)
    {
        var name = FileNameUtil.Sanitize(desiredName);
        switch (Ctx.ExistsPolicy)
        {
            case FileExistsPolicy.Skip:
                if (File.Exists(Path.Combine(Ctx.Folder, name))) return null;
                break;
            case FileExistsPolicy.AutoRename:
                name = FileNameUtil.MakeUnique(Ctx.Folder, name, Ctx.IsPathReserved);
                break;
        }
        return Path.Combine(Ctx.Folder, name);
    }

    /// <summary>Moves the finished temp file into place honouring the exists-policy.</summary>
    private static void MoveWithRetry(string from, string to, bool overwrite)
    {
        // antivirus / indexers briefly lock a freshly closed file
        for (int attempt = 0; ; attempt++)
        {
            try { File.Move(from, to, overwrite); return; }
            catch (IOException) when (attempt < 8) { Thread.Sleep(250); }
            catch (UnauthorizedAccessException) when (attempt < 8) { Thread.Sleep(250); }
        }
    }

    protected string FinalizeFile(string part, string target)
    {
        string dest = target;
        if (File.Exists(dest))
        {
            if (Ctx.ExistsPolicy == FileExistsPolicy.Overwrite) MoveWithRetry(part, dest, true);
            else
            {
                var unique = FileNameUtil.MakeUnique(Path.GetDirectoryName(dest)!, Path.GetFileName(dest), Ctx.IsPathReserved);
                dest = Path.Combine(Path.GetDirectoryName(dest)!, unique);
                MoveWithRetry(part, dest, false);
            }
        }
        else MoveWithRetry(part, dest, false);
        return dest;
    }

    public static bool IsRetryable(Exception ex)
    {
        switch (ex)
        {
            case FatalJobException: return false;
            case HttpStatusException h: return h.IsTransient;
            case UnauthorizedAccessException: return false;
            case HttpRequestException: return true;
            case SocketException: return true;
            case TimeoutException: return true;
            case ObjectDisposedException: return true;
            case InvalidOperationException: return false;
            case IOException io:
                // disk-full / sharing violations on our own file are not network hiccups
                int hr = io.HResult & 0xFFFF;
                return hr is not (0x70 or 0x27 or 0x20 or 0x21 or 0x7B);
            case OperationCanceledException: return true;   // read timeout (user cancel is filtered by callers)
            default: return false;
        }
    }

    public static string Describe(Exception ex)
    {
        if (ex is FatalJobException or HttpStatusException) return ex.Message;
        if (ex is OperationCanceledException) return "Connection timed out";
        if (ex is HttpRequestException hre) return HttpProber.DescribeNetworkError(hre);
        if (ex.InnerException is SocketException se) return HttpProber.DescribeNetworkError(se);
        return ex.Message;
    }

    protected static string? StrongETag(string? etag) => !string.IsNullOrEmpty(etag) && !etag.StartsWith("W/", StringComparison.OrdinalIgnoreCase) ? etag : null;

    protected static void SetTimestamp(string path, string? lastModified)
    {
        try
        {
            if (!string.IsNullOrEmpty(lastModified) && DateTimeOffset.TryParse(lastModified, System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.AssumeUniversal, out var dt) && dt.Year > 1980)
                File.SetLastWriteTimeUtc(path, dt.UtcDateTime);
        }
        catch { /* cosmetic */ }
    }
}
