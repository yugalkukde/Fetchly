using System.Net;
using System.Text;
using Fetchly.Core;
using Xunit;

namespace Fetchly.Tests;

/// <summary>Regression tests for issues found during the independent code review.</summary>
public class ReviewFixTests
{
    [Fact]
    public async Task Cross_Host_Redirect_Does_Not_Forward_Credentials_Or_Cookies()
    {
        using var origin = new TestServer(); using var other = new TestServer(); using var dir = new TempDir();
        var target = other.AddFile("/file.bin", 3000);
        origin.Redirects["/go"] = other.Base + "/file.bin";
        using var http = new HttpClientProvider(Env.Settings());
        var item = new DownloadItem { Url = origin.Base + "/go" };
        var ctx = Env.Ctx(item, dir.Path, http);
        ctx.Request.User = "u"; ctx.Request.Password = "p"; ctx.Request.Cookie = "session=secret"; ctx.Request.Headers.Add("X-Api-Key: topsecret");
        var res = await new HttpDownloadJob(ctx).RunAsync(CancellationToken.None);
        Assert.Equal(JobOutcome.Completed, res.Outcome);
        Assert.Null(target.LastAuth);
        Assert.Null(target.LastCookie);
    }

    [Fact]
    public async Task Same_Host_Redirect_Keeps_Credentials()
    {
        using var srv = new TestServer(); using var dir = new TempDir();
        var file = srv.AddFile("/real.bin", 3000);
        srv.Redirects["/go"] = srv.Base + "/real.bin";
        using var http = new HttpClientProvider(Env.Settings());
        var item = new DownloadItem { Url = srv.Base + "/go" };
        var ctx = Env.Ctx(item, dir.Path, http);
        ctx.Request.User = "u"; ctx.Request.Password = "p"; ctx.Request.Cookie = "a=b";
        Assert.Equal(JobOutcome.Completed, (await new HttpDownloadJob(ctx).RunAsync(CancellationToken.None)).Outcome);
        Assert.NotNull(file.LastAuth);
        Assert.Equal("a=b", file.LastCookie);
    }

    [Fact]
    public async Task ClickNLoad_Ignores_Autostart()
    {
        using var web = new TestServer(); web.AddFile("/c.bin", 1000);
        using var rig = new Rig();
        using var rs = new RemoteServices(rig.S, rig.Grabber, rig.Dm);
        var resp = await rs.HandleCnl(new HttpRequestInfo
        {
            Method = "POST", Path = "/flash/add",
            Body = Encoding.UTF8.GetBytes("urls=" + Uri.EscapeDataString(web.Base + "/c.bin") + "&autostart=1")
        });
        Assert.Equal(200, resp.Status);
        Assert.True(await Env.WaitFor(() => rig.Grabber.List.ItemCount == 1));
        await Task.Delay(500);
        Assert.Equal(0, rig.Dm.List.ItemCount);          // stayed in the grabber
        Assert.False(rig.Dm.IsRunning);
    }

    [Fact]
    public void Credentials_In_Pasted_Text_Survive_Extraction()
    {
        var urls = LinkParser.ExtractUrls("ftp://user:pw@host.example/f.bin");
        Assert.Single(urls);
        LinkParser.Normalize(urls[0], out var u, out var p);
        Assert.Equal("user", u); Assert.Equal("pw", p);
    }

    [Fact]
    public async Task Urls_Differing_Only_By_Case_Are_Different_Links()
    {
        using var srv = new TestServer(); using var rig = new Rig();
        srv.AddFile("/Id/AbC", 10); srv.AddFile("/Id/abc", 20);
        var r = await rig.Grabber.AddAsync(new AddLinksRequest { Urls = { srv.Base + "/Id/AbC", srv.Base + "/Id/abc" } });
        Assert.Equal(2, r.Added);
    }

    [Fact]
    public async Task Resume_Keeps_Partial_Data_When_Server_Briefly_Stops_Supporting_Ranges()
    {
        using var srv = new TestServer(); using var dir = new TempDir();
        var spec = srv.AddFile("/keep.bin", 6 * 1024 * 1024);
        spec.ETag = "\"k\"";
        spec.BytesPerSecond = (_, _) => 2 * 1024 * 1024;
        using var http = new HttpClientProvider(Env.Settings());
        var item = new DownloadItem { Url = srv.Base + "/keep.bin" };
        var job = new HttpDownloadJob(Env.Ctx(item, dir.Path, http, b => b.MaxConnections = 2));
        using var cts = new CancellationTokenSource();
        var t = job.RunAsync(cts.Token);
        Assert.True(await Env.WaitFor(() => job.BytesDone > 1024 * 1024));
        cts.Cancel(); await t;
        var part = item.TargetPath + ".part";
        Assert.True(File.Exists(part));

        spec.Ranges = false; spec.BytesPerSecond = null;           // hiccup: edge node ignores Range
        var r1 = await new HttpDownloadJob(Env.Ctx(item, dir.Path, http, b => b.MaxConnections = 2)).RunAsync(CancellationToken.None);
        Assert.Equal(JobOutcome.Failed, r1.Outcome);
        Assert.True(r1.Retryable);
        Assert.True(File.Exists(part));                            // partial data survived
        Assert.True(File.Exists(item.TargetPath + ".part.fstate"));

        spec.Ranges = true;
        var r2 = await new HttpDownloadJob(Env.Ctx(item, dir.Path, http, b => b.MaxConnections = 2)).RunAsync(CancellationToken.None);
        Assert.Equal(JobOutcome.Completed, r2.Outcome);
        Assert.True(FileSpec.VerifyFile(item.TargetPath!, spec.Length));
    }

    [Fact]
    public async Task Invalid_Checksum_Format_Is_Not_Reported_As_Verified()
    {
        using var srv = new TestServer(); using var rig = new Rig();
        srv.AddFile("/h.bin", 2000);
        var pkg = rig.AddPackage("P", srv.Base + "/h.bin");
        pkg.Items[0].ExpectedHash = "md5:12345";             // wrong length
        rig.Dm.Start();
        Assert.True(await Env.WaitFor(() => pkg.Items[0].State == DownloadState.Finished));
        Assert.Contains("ignored", pkg.Items[0].Detail);
        Assert.DoesNotContain("OK", pkg.Items[0].Detail);
    }

    [Fact]
    public async Task Queue_Finished_Waits_For_Extraction()
    {
        using var srv = new TestServer(); using var rig = new Rig(s => { s.AutoExtract = true; });
        var ms = new MemoryStream();
        using (var zip = new System.IO.Compression.ZipArchive(ms, System.IO.Compression.ZipArchiveMode.Create, true))
            for (int i = 0; i < 30; i++) { using var w = new StreamWriter(zip.CreateEntry($"f{i}.txt").Open()); w.Write(new string('x', 200000)); }
        var bytes = ms.ToArray();
        srv.Add("/a.zip", new FileSpec { Content = bytes, Length = bytes.Length });
        var pkg = rig.AddPackage("Z", srv.Base + "/a.zip");
        pkg.ExtractAfter = true;
        bool finishedBeforeExtract = false;
        rig.Dm.QueueFinished += () => finishedBeforeExtract = !pkg.Extracted;
        rig.Dm.Start();
        Assert.True(await Env.WaitFor(() => rig.QueueFinished == 1));
        Assert.False(finishedBeforeExtract);
    }

    [Fact]
    public async Task Concurrent_Downloads_With_The_Same_File_Name_Get_Different_Files()
    {
        using var srv = new TestServer(); using var rig = new Rig(s => { s.MaxConcurrentDownloads = 6; s.MaxConnectionsPerDownload = 1; });
        var spec = srv.AddFile("/dup.bin", 400_000);
        spec.BytesPerSecond = (_, _) => 800_000;
        var urls = Enumerable.Range(0, 6).Select(i => srv.Base + $"/dup.bin?copy={i}").ToArray();
        var pkg = rig.AddPackage("Dup", urls);
        rig.Dm.Start();
        Assert.True(await Rig.AllIn(pkg.Items, DownloadState.Finished));
        var paths = pkg.Items.Select(i => i.TargetPath!).ToList();
        Assert.Equal(6, paths.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        foreach (var p in paths) Assert.True(FileSpec.VerifyFile(p, 400_000), p);
    }

    [Fact]
    public async Task Session_And_Lifetime_Bytes_Are_Counted_Live_And_On_Stop()
    {
        using var srv = new TestServer(); using var rig = new Rig(s => { s.MaxConnectionsPerDownload = 1; });
        var spec = srv.AddFile("/count.bin", 3_000_000);
        spec.BytesPerSecond = (_, _) => 1_000_000;
        var pkg = rig.AddPackage("C", srv.Base + "/count.bin");
        var item = pkg.Items[0];
        rig.Dm.Start();
        // the counters move while the download is still running
        Assert.True(await Env.WaitFor(() => rig.Dm.SessionBytes > 300_000 && item.State == DownloadState.Downloading, 20000));
        Assert.True(rig.S.LifetimeBytes > 300_000);
        long mid = rig.Dm.SessionBytes;
        Assert.True(mid < 3_000_000);

        // stopping keeps what was transferred
        rig.Dm.Stop();
        Assert.True(await Env.WaitFor(() => item.State == DownloadState.Stopped, 15000));
        long afterStop = rig.Dm.SessionBytes;
        Assert.True(afterStop >= mid && afterStop <= 3_000_000);
        Assert.Equal(afterStop, rig.S.LifetimeBytes);

        // resuming only adds the rest, the already-downloaded part is not counted twice
        spec.BytesPerSecond = null;
        rig.Dm.Start();
        Assert.True(await Env.WaitFor(() => item.State == DownloadState.Finished, 20000));
        Assert.InRange(rig.Dm.SessionBytes, 3_000_000, 3_000_000 + 300_000);     // small slack: a resume re-reads at most one buffer per connection
        Assert.Equal(rig.Dm.SessionBytes, rig.S.LifetimeBytes);
    }

    [Fact]
    public void Extract_Subfolder_Uses_Archive_Base_Name()
    {
        Assert.Equal("game.v1.2", Extractor.ArchiveBaseName("game.v1.2.rar"));
        Assert.Equal("Show", Extractor.ArchiveBaseName("Show.part03.rar"));
    }
}
