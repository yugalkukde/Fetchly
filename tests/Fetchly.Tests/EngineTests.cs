using System.Diagnostics;
using Fetchly.Core;
using Xunit;

namespace Fetchly.Tests;

public class EngineTests
{
    private static HttpClientProvider Http() => new(Env.Settings());

    private static async Task<(JobResult res, DownloadItem item)> Run(TestServer srv, string path, TempDir dir,
        Action<JobContextBuilder>? tweak = null, Action<DownloadItem>? prep = null)
    {
        var item = new DownloadItem { Url = srv.Base + path };
        prep?.Invoke(item);
        using var http = Http();
        var job = new HttpDownloadJob(Env.Ctx(item, dir.Path, http, tweak));
        var res = await job.RunAsync(CancellationToken.None);
        return (res, item);
    }

    [Fact]
    public async Task MultiConnection_Download_Is_Correct_And_Parallel()
    {
        using var srv = new TestServer(); using var dir = new TempDir();
        var spec = srv.AddFile("/big.bin", 24 * 1024 * 1024 + 123);
        var (res, item) = await Run(srv, "/big.bin", dir, b => { b.MaxConnections = 8; b.MinSegment = 1024 * 1024; });
        Assert.Equal(JobOutcome.Completed, res.Outcome);
        Assert.True(FileSpec.VerifyFile(Path.Combine(dir.Path, "big.bin"), spec.Length));
        Assert.True(spec.MaxActive > 1, $"expected parallel connections, saw {spec.MaxActive}");
        Assert.False(File.Exists(Path.Combine(dir.Path, "big.bin.part")));
        Assert.False(File.Exists(Path.Combine(dir.Path, "big.bin.part.fstate")));
        Assert.Equal(spec.Length, item.TotalSize);
    }

    [Fact]
    public async Task NoRangeSupport_Falls_Back_To_Single_Connection()
    {
        using var srv = new TestServer(); using var dir = new TempDir();
        var spec = srv.AddFile("/nr.bin", 5 * 1024 * 1024, ranges: false);
        var (res, _) = await Run(srv, "/nr.bin", dir, b => b.MaxConnections = 8);
        Assert.Equal(JobOutcome.Completed, res.Outcome);
        Assert.True(FileSpec.VerifyFile(Path.Combine(dir.Path, "nr.bin"), spec.Length));
        Assert.Equal(1, spec.MaxActive);          // never more than one connection at a time
        Assert.Equal(2, spec.Requests);           // probe + one transfer
    }

    [Fact]
    public async Task Unknown_Length_Chunked_Download()
    {
        using var srv = new TestServer(); using var dir = new TempDir();
        var spec = srv.Add("/chunk.bin", new FileSpec { Length = 3_000_000, Chunked = true, Ranges = false });
        var (res, item) = await Run(srv, "/chunk.bin", dir);
        Assert.Equal(JobOutcome.Completed, res.Outcome);
        Assert.True(FileSpec.VerifyFile(Path.Combine(dir.Path, "chunk.bin"), 3_000_000));
        Assert.Equal(3_000_000, item.TotalSize);
    }

    [Fact]
    public async Task Empty_File_Downloads()
    {
        using var srv = new TestServer(); using var dir = new TempDir();
        srv.AddFile("/empty.txt", 0);
        var (res, _) = await Run(srv, "/empty.txt", dir);
        Assert.Equal(JobOutcome.Completed, res.Outcome);
        Assert.Equal(0, new FileInfo(Path.Combine(dir.Path, "empty.txt")).Length);
    }

    [Fact]
    public async Task Small_File_Single_Segment()
    {
        using var srv = new TestServer(); using var dir = new TempDir();
        var spec = srv.AddFile("/small.bin", 1000);
        var (res, _) = await Run(srv, "/small.bin", dir, b => b.MinSegment = 1024 * 1024);
        Assert.Equal(JobOutcome.Completed, res.Outcome);
        Assert.True(FileSpec.VerifyFile(Path.Combine(dir.Path, "small.bin"), 1000));
    }

    [Fact]
    public async Task Retries_After_Connection_Drops_And_Result_Is_Correct()
    {
        using var srv = new TestServer(); using var dir = new TempDir();
        var spec = srv.AddFile("/flaky.bin", 8 * 1024 * 1024);
        // every first 6 requests die after 300 KB
        spec.FailAfter = i => i <= 6 ? 300 * 1024 : null;
        var (res, _) = await Run(srv, "/flaky.bin", dir, b => { b.MaxConnections = 3; b.MaxRetries = 6; });
        Assert.Equal(JobOutcome.Completed, res.Outcome);
        Assert.True(FileSpec.VerifyFile(Path.Combine(dir.Path, "flaky.bin"), spec.Length));
        Assert.True(spec.Requests > 3);
    }

    [Fact]
    public async Task NotFound_Is_Offline()
    {
        using var srv = new TestServer(); using var dir = new TempDir();
        var (res, _) = await Run(srv, "/missing.bin", dir);
        Assert.Equal(JobOutcome.Offline, res.Outcome);
        Assert.False(res.Retryable);
    }

    [Fact]
    public async Task ServerError_Is_Retryable_Failure()
    {
        using var srv = new TestServer(); using var dir = new TempDir();
        srv.Add("/err.bin", new FileSpec { Length = 100, StatusOverride = 503 });
        var (res, _) = await Run(srv, "/err.bin", dir);
        Assert.Equal(JobOutcome.Failed, res.Outcome);
        Assert.True(res.Retryable);
    }

    [Fact]
    public async Task Forbidden_Is_Fatal()
    {
        using var srv = new TestServer(); using var dir = new TempDir();
        srv.Add("/denied.bin", new FileSpec { Length = 100, StatusOverride = 403 });
        var (res, _) = await Run(srv, "/denied.bin", dir);
        Assert.Equal(JobOutcome.Failed, res.Outcome);
        Assert.False(res.Retryable);
    }

    [Fact]
    public async Task ContentDisposition_Name_Is_Used()
    {
        using var srv = new TestServer(); using var dir = new TempDir();
        srv.Add("/dl", new FileSpec { Length = 5000, Disposition = "attachment; filename=\"report 2024.pdf\"" });
        var (res, item) = await Run(srv, "/dl", dir);
        Assert.Equal(JobOutcome.Completed, res.Outcome);
        Assert.Equal("report 2024.pdf", item.FileName);
        Assert.True(File.Exists(Path.Combine(dir.Path, "report 2024.pdf")));
    }

    [Fact]
    public async Task Malicious_ContentDisposition_Cannot_Escape_Folder()
    {
        using var srv = new TestServer(); using var dir = new TempDir();
        srv.Add("/evil", new FileSpec { Length = 100, Disposition = "attachment; filename=\"..\\..\\evil.txt\"" });
        var (res, item) = await Run(srv, "/evil", dir);
        Assert.Equal(JobOutcome.Completed, res.Outcome);
        Assert.Equal("evil.txt", item.FileName);
        Assert.Equal(dir.Path, Path.GetDirectoryName(item.TargetPath));
    }

    [Fact]
    public async Task Redirect_Is_Followed()
    {
        using var srv = new TestServer(); using var dir = new TempDir();
        var spec = srv.AddFile("/real/data.bin", 2_000_000);
        srv.Redirects["/go"] = srv.Base + "/real/data.bin";
        var (res, item) = await Run(srv, "/go", dir);
        Assert.Equal(JobOutcome.Completed, res.Outcome);
        Assert.Equal("data.bin", item.FileName);
        Assert.True(FileSpec.VerifyFile(Path.Combine(dir.Path, "data.bin"), spec.Length));
    }

    [Fact]
    public async Task Exists_Policy_AutoRename_Skip_Overwrite()
    {
        using var srv = new TestServer(); using var dir = new TempDir();
        var spec = srv.AddFile("/same.bin", 100_000);
        File.WriteAllText(Path.Combine(dir.Path, "same.bin"), "old");

        var (r1, i1) = await Run(srv, "/same.bin", dir, b => b.Policy = FileExistsPolicy.AutoRename);
        Assert.Equal(JobOutcome.Completed, r1.Outcome);
        Assert.Equal("same (1).bin", i1.FileName);
        Assert.Equal("old", File.ReadAllText(Path.Combine(dir.Path, "same.bin")));

        var (r2, _) = await Run(srv, "/same.bin", dir, b => b.Policy = FileExistsPolicy.Skip);
        Assert.Equal(JobOutcome.Skipped, r2.Outcome);

        var (r3, _) = await Run(srv, "/same.bin", dir, b => b.Policy = FileExistsPolicy.Overwrite);
        Assert.Equal(JobOutcome.Completed, r3.Outcome);
        Assert.True(FileSpec.VerifyFile(Path.Combine(dir.Path, "same.bin"), spec.Length));
    }

    [Fact]
    public async Task Stop_And_Resume_Completes_With_Correct_Data()
    {
        using var srv = new TestServer(); using var dir = new TempDir();
        var spec = srv.AddFile("/resume.bin", 12 * 1024 * 1024);
        spec.ETag = "\"v1\"";
        spec.BytesPerSecond = (_, _) => 3 * 1024 * 1024;           // per connection
        var item = new DownloadItem { Url = srv.Base + "/resume.bin" };
        using var http = Http();
        var ctx = Env.Ctx(item, dir.Path, http, b => { b.MaxConnections = 4; b.MinSegment = 512 * 1024; });
        var job = new HttpDownloadJob(ctx);
        using var cts = new CancellationTokenSource();
        var task = job.RunAsync(cts.Token);
        Assert.True(await Env.WaitFor(() => job.BytesDone > 2 * 1024 * 1024));
        cts.Cancel();
        var r1 = await task;
        Assert.Equal(JobOutcome.Stopped, r1.Outcome);
        var part = item.TargetPath + ".part";
        Assert.True(File.Exists(part));
        Assert.True(File.Exists(item.TargetPath + ".part.fstate"));
        long afterStop = job.BytesDone;
        Assert.InRange(afterStop, 1, spec.Length - 1);

        spec.BytesPerSecond = null;
        spec.RangeHeaders.Clear();
        var job2 = new HttpDownloadJob(Env.Ctx(item, dir.Path, http, b => { b.MaxConnections = 4; b.MinSegment = 512 * 1024; }));
        var r2 = await job2.RunAsync(CancellationToken.None);
        Assert.Equal(JobOutcome.Completed, r2.Outcome);
        Assert.True(FileSpec.VerifyFile(Path.Combine(dir.Path, "resume.bin"), spec.Length));
        // resumed run must not have re-requested from byte 0 for everything
        // (the single "bytes=0-0" request is the validation probe)
        Assert.DoesNotContain(spec.RangeHeaders, h => h != "bytes=0-0" && h.StartsWith("bytes=0-"));
        Assert.True(spec.RangeHeaders.Count(h => h != "bytes=0-0") >= 1);
        Assert.True(job2.BytesDone >= afterStop - 4 * 128 * 1024, "resume should start from saved progress");
    }

    [Fact]
    public async Task Resume_Restarts_When_Remote_File_Changed()
    {
        using var srv = new TestServer(); using var dir = new TempDir();
        var spec = srv.AddFile("/chg.bin", 6 * 1024 * 1024);
        spec.ETag = "\"A\"";
        spec.BytesPerSecond = (_, _) => 2 * 1024 * 1024;
        var item = new DownloadItem { Url = srv.Base + "/chg.bin" };
        using var http = Http();
        var job = new HttpDownloadJob(Env.Ctx(item, dir.Path, http, b => b.MaxConnections = 2));
        using var cts = new CancellationTokenSource();
        var t = job.RunAsync(cts.Token);
        Assert.True(await Env.WaitFor(() => job.BytesDone > 1024 * 1024));
        cts.Cancel(); await t;

        spec.ETag = "\"B\"";                       // file changed on the server
        spec.BytesPerSecond = null;
        var res = await new HttpDownloadJob(Env.Ctx(item, dir.Path, http, b => b.MaxConnections = 2)).RunAsync(CancellationToken.None);
        Assert.Equal(JobOutcome.Completed, res.Outcome);
        Assert.True(FileSpec.VerifyFile(Path.Combine(dir.Path, "chg.bin"), spec.Length));
    }

    [Fact]
    public async Task Dynamic_Segmentation_Steals_From_Slow_Connection()
    {
        using var srv = new TestServer(); using var dir = new TempDir();
        var spec = srv.AddFile("/steal.bin", 16 * 1024 * 1024);
        // request starting at 0 is very slow, everything else fast
        spec.BytesPerSecond = (_, start) => start == 0 ? 400 * 1024 : 0;
        var sw = Stopwatch.StartNew();
        var (res, _) = await Run(srv, "/steal.bin", dir, b => { b.MaxConnections = 2; b.MinSegment = 512 * 1024; });
        Assert.Equal(JobOutcome.Completed, res.Outcome);
        Assert.True(FileSpec.VerifyFile(Path.Combine(dir.Path, "steal.bin"), spec.Length));
        // 2 initial requests + at least one steal (a re-split of the slow half)
        Assert.True(spec.Requests >= 3, $"requests={spec.Requests}");
        // without stealing the slow half (8 MB at 400 KB/s) would take ~20 s
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(15), $"took {sw.Elapsed}");
    }

    [Fact]
    public async Task Speed_Limit_Is_Respected()
    {
        using var srv = new TestServer(); using var dir = new TempDir();
        var spec = srv.AddFile("/lim.bin", 3 * 1024 * 1024);
        var global = new RateLimiter { BytesPerSecond = 1024 * 1024 };
        var sw = Stopwatch.StartNew();
        var (res, _) = await Run(srv, "/lim.bin", dir, b => { b.Global = global; b.MaxConnections = 4; b.MinSegment = 256 * 1024; });
        sw.Stop();
        Assert.Equal(JobOutcome.Completed, res.Outcome);
        Assert.InRange(sw.Elapsed.TotalSeconds, 2.0, 6.0);   // 3 MB @ 1 MB/s (0.25 s burst allowance)
    }

    [Fact]
    public async Task Basic_Auth_Is_Sent()
    {
        using var srv = new TestServer(); using var dir = new TempDir();
        var spec = srv.AddFile("/secret.bin", 5000);
        using var http = Http();
        var item = new DownloadItem { Url = srv.Base + "/secret.bin" };
        var ctx = Env.Ctx(item, dir.Path, http);
        ctx.Request.User = "alice"; ctx.Request.Password = "p@ss";
        var res = await new HttpDownloadJob(ctx).RunAsync(CancellationToken.None);
        Assert.Equal(JobOutcome.Completed, res.Outcome);
        Assert.Equal("Basic " + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes("alice:p@ss")), spec.LastAuth);
    }

    [Fact]
    public async Task Disk_Is_Left_Clean_On_404()
    {
        using var srv = new TestServer(); using var dir = new TempDir();
        await Run(srv, "/nope.bin", dir);
        Assert.Empty(Directory.GetFileSystemEntries(dir.Path));
    }

    [Fact]
    public async Task RateLimiter_Unlimited_Does_Not_Delay()
    {
        var rl = new RateLimiter();
        var sw = Stopwatch.StartNew();
        for (int i = 0; i < 1000; i++) await rl.WaitAsync(1_000_000, CancellationToken.None);
        Assert.True(sw.ElapsedMilliseconds < 500);
    }

    [Fact]
    public async Task RateLimiter_Limits_Throughput()
    {
        var rl = new RateLimiter { BytesPerSecond = 100_000 };
        var sw = Stopwatch.StartNew();
        for (int i = 0; i < 30; i++) await rl.WaitAsync(10_000, CancellationToken.None);   // 300 KB
        Assert.InRange(sw.Elapsed.TotalSeconds, 2.2, 4.0);
    }
}
