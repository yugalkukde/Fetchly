using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using Fetchly.Core;
using Xunit;

namespace Fetchly.Tests;

public sealed class Rig : IDisposable
{
    public TempDir Dir = new();
    public AppSettings S;
    public HttpClientProvider Http;
    public AccountManager Accounts;
    public DownloadManager Dm;
    public LinkGrabber Grabber;
    public int QueueFinished;
    public List<DownloadItem> Failed = new();

    public Rig(Action<AppSettings>? tweak = null)
    {
        AppPaths.Override(Dir.Path);
        S = Env.Settings(s => { s.DownloadFolder = Dir.Sub("downloads"); s.MaxConnectionsPerDownload = 2; s.MinSegmentSizeKB = 256; tweak?.Invoke(s); });
        Http = new HttpClientProvider(S);
        Accounts = new AccountManager(Path.Combine(Dir.Path, "accounts.json"));
        Dm = new DownloadManager(S, Http, Accounts, Path.Combine(Dir.Path, "list.json"), new HistoryStore(Path.Combine(Dir.Path, "history.json")));
        Dm.QueueFinished += () => Interlocked.Increment(ref QueueFinished);
        Dm.ItemFailed += i => { lock (Failed) Failed.Add(i); };
        Grabber = new LinkGrabber(S, Http, Dm, Accounts);
        Dm.StartScheduler();
    }

    public DownloadPackage AddPackage(string name, params string[] urls)
    {
        var p = new DownloadPackage { Name = name, Folder = Dir.Sub("dl-" + name) };
        Dm.List.AddItems(p, urls.Select(u => new DownloadItem { Url = u }));
        return p;
    }

    public static Task<bool> AllIn(IEnumerable<DownloadItem> items, DownloadState st, int timeoutMs = 30000)
    {
        var arr = items.ToArray();
        return Env.WaitFor(() => arr.All(i => i.State == st), timeoutMs);
    }

    public void Dispose() { Dm.Dispose(); Http.Dispose(); Dir.Dispose(); }
}

public class ManagerTests
{
    [Fact]
    public async Task Queue_Runs_All_With_Concurrency_Limit_And_Fires_Events()
    {
        using var srv = new TestServer(); using var rig = new Rig(s => { s.MaxConcurrentDownloads = 2; s.MaxConnectionsPerDownload = 1; });
        for (int i = 0; i < 5; i++) srv.Add($"/f{i}.bin", new FileSpec { Length = 600_000, BytesPerSecond = (_, _) => 500_000 });
        var pkg = rig.AddPackage("P", Enumerable.Range(0, 5).Select(i => srv.Base + $"/f{i}.bin").ToArray());
        int maxRunning = 0;
        using var stop = new CancellationTokenSource();
        var sampler = Task.Run(async () => { while (!stop.IsCancellationRequested) { maxRunning = Math.Max(maxRunning, rig.Dm.RunningCount); await Task.Delay(5); } });
        rig.Dm.Start();
        Assert.True(await Rig.AllIn(pkg.Items, DownloadState.Finished));
        stop.Cancel(); await sampler;
        Assert.Equal(2, maxRunning);
        Assert.True(await Env.WaitFor(() => rig.QueueFinished == 1));
        Assert.False(rig.Dm.IsRunning);
        foreach (var i in pkg.Items) Assert.True(FileSpec.VerifyFile(i.TargetPath!, 600_000));
        Assert.Equal(5, rig.Dm.History.Entries.Count);
        Assert.Equal(3_000_000, rig.Dm.SessionBytes);
    }

    [Fact]
    public async Task Nothing_Starts_Until_Queue_Is_Started()
    {
        using var srv = new TestServer(); using var rig = new Rig();
        srv.AddFile("/a.bin", 1000);
        var pkg = rig.AddPackage("P", srv.Base + "/a.bin");
        await Task.Delay(800);
        Assert.Equal(DownloadState.Queued, pkg.Items[0].State);
        Assert.Equal(0, srv.Files["/a.bin"].Requests);
    }

    [Fact]
    public async Task Priority_Decides_Start_Order()
    {
        using var srv = new TestServer(); using var rig = new Rig(s => s.MaxConcurrentDownloads = 1);
        srv.AddFile("/a.bin", 50_000); srv.AddFile("/b.bin", 50_000); srv.AddFile("/c.bin", 50_000);
        var pkg = rig.AddPackage("P", srv.Base + "/a.bin", srv.Base + "/b.bin", srv.Base + "/c.bin");
        pkg.Items[2].Priority = LinkPriority.Highest;
        pkg.Items[1].Priority = LinkPriority.High;
        rig.Dm.Start();
        Assert.True(await Rig.AllIn(pkg.Items, DownloadState.Finished));
        Assert.Equal("/c.bin", srv.RequestLog.First());
        Assert.True(srv.RequestLog.IndexOf("/b.bin") < srv.RequestLog.IndexOf("/a.bin"));
    }

    [Fact]
    public async Task Disabled_Items_Are_Skipped_And_Force_Start_Works_While_Stopped()
    {
        using var srv = new TestServer(); using var rig = new Rig();
        srv.AddFile("/on.bin", 20_000); srv.AddFile("/off.bin", 20_000);
        var pkg = rig.AddPackage("P", srv.Base + "/on.bin", srv.Base + "/off.bin");
        pkg.Items[1].Enabled = false;
        rig.Dm.Start();
        Assert.True(await Env.WaitFor(() => pkg.Items[0].State == DownloadState.Finished));
        Assert.True(await Env.WaitFor(() => rig.QueueFinished == 1));
        Assert.Equal(DownloadState.Queued, pkg.Items[1].State);
        Assert.Equal(0, srv.Files["/off.bin"].Requests);

        rig.Dm.ForceStart(new[] { pkg.Items[1] });                // queue is stopped, force ignores that
        Assert.True(await Env.WaitFor(() => pkg.Items[1].State == DownloadState.Finished));
        Assert.True(pkg.Items[1].Enabled);
    }

    [Fact]
    public async Task Auto_Retry_Recovers_From_Transient_Server_Errors()
    {
        using var srv = new TestServer(); using var rig = new Rig(s => { s.AutoRetryCount = 3; s.AutoRetryDelaySeconds = 1; });
        srv.Add("/flaky.bin", new FileSpec { Length = 100_000, StatusFor = i => i <= 2 ? 503 : null });
        var pkg = rig.AddPackage("P", srv.Base + "/flaky.bin");
        rig.Dm.Start();
        Assert.True(await Env.WaitFor(() => pkg.Items[0].State == DownloadState.Waiting, 10000));
        Assert.NotNull(pkg.Items[0].RetryAt);
        Assert.True(await Env.WaitFor(() => pkg.Items[0].State == DownloadState.Finished, 20000));
        Assert.True(FileSpec.VerifyFile(pkg.Items[0].TargetPath!, 100_000));
        Assert.Equal(0, pkg.Items[0].RetryCount);                       // reset after success
    }

    [Fact]
    public async Task Gives_Up_After_Retries_And_Can_Be_Restarted()
    {
        using var srv = new TestServer(); using var rig = new Rig(s => { s.AutoRetryCount = 1; s.AutoRetryDelaySeconds = 1; });
        var spec = srv.Add("/dead.bin", new FileSpec { Length = 1000, StatusOverride = 503 });
        var pkg = rig.AddPackage("P", srv.Base + "/dead.bin");
        rig.Dm.Start();
        Assert.True(await Env.WaitFor(() => pkg.Items[0].State == DownloadState.Failed, 20000));
        Assert.Contains("503", pkg.Items[0].Error);
        Assert.Single(rig.Failed);

        spec.StatusOverride = null;
        rig.Dm.StartItems(pkg.Items);                                   // user presses "retry"
        Assert.True(await Env.WaitFor(() => pkg.Items[0].State == DownloadState.Finished, 15000));
    }

    [Fact]
    public async Task Offline_File_Is_Marked_Offline_And_Not_Retried()
    {
        using var srv = new TestServer(); using var rig = new Rig(s => s.AutoRetryCount = 5);
        var pkg = rig.AddPackage("P", srv.Base + "/gone.bin");
        rig.Dm.Start();
        Assert.True(await Env.WaitFor(() => pkg.Items[0].State == DownloadState.Offline));
        Assert.Equal(Availability.Offline, pkg.Items[0].Availability);
        await Task.Delay(1500);
        Assert.Equal(DownloadState.Offline, pkg.Items[0].State);
        Assert.Equal(0, pkg.Items[0].RetryCount);
    }

    [Fact]
    public async Task Stop_Keeps_Progress_And_Start_Resumes()
    {
        using var srv = new TestServer(); using var rig = new Rig();
        var spec = srv.Add("/long.bin", new FileSpec { Length = 8 * 1024 * 1024, BytesPerSecond = (_, _) => 1024 * 1024, ETag = "\"x\"" });
        var pkg = rig.AddPackage("P", srv.Base + "/long.bin");
        var item = pkg.Items[0];
        rig.Dm.Start();
        Assert.True(await Env.WaitFor(() => item.Downloaded > 1_500_000));
        Assert.True(item.Speed > 0);
        Assert.True(item.Connections >= 1);
        rig.Dm.Stop();
        Assert.True(await Env.WaitFor(() => item.State == DownloadState.Stopped));
        Assert.Equal(0, item.Speed);
        Assert.True(File.Exists(item.TargetPath + ".part"));
        long keep = item.Downloaded;
        Assert.True(keep > 0);

        spec.BytesPerSecond = null;
        rig.Dm.Start();
        Assert.True(await Env.WaitFor(() => item.State == DownloadState.Finished));
        Assert.True(FileSpec.VerifyFile(item.TargetPath!, spec.Length));
    }

    [Fact]
    public async Task Per_Host_Limit_Serialises_Same_Host()
    {
        using var srv = new TestServer(); using var rig = new Rig(s => { s.MaxConcurrentDownloads = 4; s.MaxDownloadsPerHost = 1; s.MaxConnectionsPerDownload = 1; });
        for (int i = 0; i < 3; i++) srv.Add($"/h{i}.bin", new FileSpec { Length = 300_000, BytesPerSecond = (_, _) => 600_000 });
        var pkg = rig.AddPackage("P", Enumerable.Range(0, 3).Select(i => srv.Base + $"/h{i}.bin").ToArray());
        int maxRunning = 0;
        using var stop = new CancellationTokenSource();
        var sampler = Task.Run(async () => { while (!stop.IsCancellationRequested) { maxRunning = Math.Max(maxRunning, rig.Dm.RunningCount); await Task.Delay(5); } });
        rig.Dm.Start();
        Assert.True(await Rig.AllIn(pkg.Items, DownloadState.Finished));
        stop.Cancel(); await sampler;
        Assert.Equal(1, maxRunning);
    }

    [Fact]
    public async Task Global_Speed_Limit_From_Settings()
    {
        using var srv = new TestServer(); using var rig = new Rig(s => { s.SpeedLimitEnabled = true; s.SpeedLimitKB = 512; });
        srv.AddFile("/s.bin", 1_536_000);
        var pkg = rig.AddPackage("P", srv.Base + "/s.bin");
        var sw = System.Diagnostics.Stopwatch.StartNew();
        rig.Dm.Start();
        Assert.True(await Env.WaitFor(() => pkg.Items[0].State == DownloadState.Finished));
        Assert.InRange(sw.Elapsed.TotalSeconds, 2.0, 8.0);                 // 1.5 MB at 512 KB/s ≈ 3 s
    }

    [Fact]
    public async Task Hash_Mismatch_Fails_And_Match_Succeeds()
    {
        using var srv = new TestServer(); using var rig = new Rig();
        srv.AddFile("/h.bin", 4000);
        var data = Enumerable.Range(0, 4000).Select(i => FileSpec.At(i)).ToArray();
        var md5 = Convert.ToHexString(MD5.HashData(data)).ToLowerInvariant();
        var pkg = rig.AddPackage("P", srv.Base + "/h.bin", srv.Base + "/h.bin?copy=1");
        srv.Files["/h.bin"].Length = 4000;
        pkg.Items[0].ExpectedHash = "md5:" + md5;
        pkg.Items[1].ExpectedHash = "md5:" + new string('0', 32);
        rig.Dm.Start();
        Assert.True(await Env.WaitFor(() => pkg.Items[0].State == DownloadState.Finished && pkg.Items[1].State == DownloadState.Failed));
        Assert.Contains("Checksum mismatch", pkg.Items[1].Error);
    }

    [Fact]
    public async Task Package_Is_Extracted_After_Last_File_And_Archives_Deleted()
    {
        using var srv = new TestServer(); using var rig = new Rig(s => { s.AutoExtract = true; s.ExtractDeleteArchives = true; });
        var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, true))
        {
            foreach (var (n, c) in new[] { ("x.txt", "XXX"), ("d/y.txt", "YYY") }) { using var w = new StreamWriter(zip.CreateEntry(n).Open()); w.Write(c); }
        }
        var bytes = ms.ToArray();
        srv.Add("/arc.zip", new FileSpec { Content = bytes, Length = bytes.Length });
        srv.AddFile("/readme.txt", 100);
        var pkg = rig.AddPackage("Arc", srv.Base + "/arc.zip", srv.Base + "/readme.txt");
        pkg.ExtractAfter = true;
        rig.Dm.Start();
        Assert.True(await Env.WaitFor(() => pkg.Extracted, 20000));
        Assert.Equal("XXX", File.ReadAllText(Path.Combine(pkg.Folder, "x.txt")));
        Assert.Equal("YYY", File.ReadAllText(Path.Combine(pkg.Folder, "d", "y.txt")));
        Assert.False(File.Exists(Path.Combine(pkg.Folder, "arc.zip")));
        Assert.Contains("Extracted 2", pkg.ExtractStatus);
    }

    [Fact]
    public async Task State_Persists_Across_Restart()
    {
        using var srv = new TestServer(); using var rig = new Rig();
        srv.AddFile("/p.bin", 1000);
        var pkg = rig.AddPackage("Persist", srv.Base + "/p.bin");
        pkg.Items[0].Priority = LinkPriority.High;
        rig.Dm.SaveNow();
        var dm2 = new DownloadManager(rig.S, rig.Http, rig.Accounts, Path.Combine(rig.Dir.Path, "list.json"), new HistoryStore(Path.Combine(rig.Dir.Path, "history.json")));
        dm2.Load();
        var items = dm2.List.SnapshotItems();
        Assert.Single(items);
        Assert.Equal(LinkPriority.High, items[0].Priority);
        Assert.Equal("Persist", items[0].Package!.Name);
        await Task.CompletedTask;
    }

    [Fact]
    public async Task Reset_Remove_And_Rename()
    {
        using var srv = new TestServer(); using var rig = new Rig();
        srv.AddFile("/r.bin", 5000);
        var pkg = rig.AddPackage("P", srv.Base + "/r.bin");
        var item = pkg.Items[0];
        rig.Dm.Start();
        Assert.True(await Env.WaitFor(() => item.State == DownloadState.Finished));
        var path = item.TargetPath!;
        Assert.True(File.Exists(path));

        Assert.True(rig.Dm.Rename(item, "renamed.dat", out var err), err);
        Assert.False(File.Exists(path));
        Assert.True(File.Exists(Path.Combine(pkg.Folder, "renamed.dat")));
        Assert.False(rig.Dm.Rename(item, "..\\..\\x", out _) && item.TargetPath!.Contains(".."));

        await rig.Dm.ResetItemsAsync(new[] { item });
        Assert.False(File.Exists(Path.Combine(pkg.Folder, "renamed.dat")));
        Assert.Equal(DownloadState.Queued, item.State);
        Assert.Null(item.TargetPath);

        await rig.Dm.RemoveItemsAsync(new[] { item }, deleteFiles: true);
        Assert.Equal(0, rig.Dm.List.ItemCount);
    }

    [Fact]
    public async Task Schedule_Window_Blocks_Then_Allows()
    {
        using var srv = new TestServer(); using var rig = new Rig();
        srv.AddFile("/sch.bin", 5000);
        var now = DateTime.Now.TimeOfDay;
        rig.S.Schedules.Add(new ScheduleRule { Kind = ScheduleKind.DownloadWindow, Start = now + TimeSpan.FromHours(2) > TimeSpan.FromHours(23.5) ? TimeSpan.FromHours(1) : now + TimeSpan.FromHours(2), End = now + TimeSpan.FromHours(2) > TimeSpan.FromHours(23.5) ? TimeSpan.FromHours(1.5) : now + TimeSpan.FromHours(2.5) });
        var pkg = rig.AddPackage("P", srv.Base + "/sch.bin");
        // make sure the rule is really inactive right now
        var rule = rig.S.Schedules[0];
        if (rule.IsActive(DateTime.Now)) { rule.Start = now + TimeSpan.FromMinutes(1) < TimeSpan.FromHours(23.9) ? now + TimeSpan.FromMinutes(30) : TimeSpan.FromHours(1); rule.End = rule.Start + TimeSpan.FromMinutes(5); }
        Assert.False(rule.IsActive(DateTime.Now));
        rig.Dm.Start();
        await Task.Delay(1000);
        Assert.Equal(DownloadState.Queued, pkg.Items[0].State);
        Assert.True(rig.Dm.ScheduleBlocked);

        rule.Start = TimeSpan.Zero; rule.End = TimeSpan.Zero;          // always on
        Assert.True(await Env.WaitFor(() => pkg.Items[0].State == DownloadState.Finished));
    }

    [Fact]
    public async Task Schedule_Closing_Window_Pauses_Running_Download_And_Resumes_Later()
    {
        using var srv = new TestServer(); using var rig = new Rig();
        var spec = srv.Add("/win.bin", new FileSpec { Length = 6 * 1024 * 1024, BytesPerSecond = (_, _) => 1024 * 1024, ETag = "\"w\"" });
        var always = new ScheduleRule { Kind = ScheduleKind.DownloadWindow, Start = TimeSpan.Zero, End = TimeSpan.Zero };
        rig.S.Schedules.Add(always);
        var pkg = rig.AddPackage("P", srv.Base + "/win.bin");
        rig.Dm.Start();
        Assert.True(await Env.WaitFor(() => pkg.Items[0].Downloaded > 1_000_000));
        always.Enabled = false;                                         // no window rule active -> hmm: no rules means allowed
        rig.S.Schedules.Add(new ScheduleRule { Kind = ScheduleKind.DownloadWindow, Start = TimeSpan.FromHours(3), End = TimeSpan.FromHours(3.01), Days = 0 });   // exists but never active
        Assert.True(await Env.WaitFor(() => pkg.Items[0].State == DownloadState.Queued && !rig.Dm.IsItemRunning(pkg.Items[0]), 10000));
        Assert.True(File.Exists(pkg.Items[0].TargetPath + ".part"));
        spec.BytesPerSecond = null;
        rig.S.Schedules.Clear();
        Assert.True(await Env.WaitFor(() => pkg.Items[0].State == DownloadState.Finished));
        Assert.True(FileSpec.VerifyFile(pkg.Items[0].TargetPath!, spec.Length));
    }

    [Fact]
    public async Task Account_Credentials_Are_Used_For_Matching_Host()
    {
        using var srv = new TestServer(); using var rig = new Rig();
        var spec = srv.AddFile("/priv.bin", 2000);
        rig.Accounts.Accounts.Add(new Account { HostPattern = "127.0.0.1", Username = "carol", Password = "pw" });
        var pkg = rig.AddPackage("P", srv.Base + "/priv.bin");
        rig.Dm.Start();
        Assert.True(await Env.WaitFor(() => pkg.Items[0].State == DownloadState.Finished));
        Assert.Equal("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("carol:pw")), spec.LastAuth);
    }

    [Fact]
    public async Task Stop_Mark_Stops_Queue_After_Item()
    {
        using var srv = new TestServer(); using var rig = new Rig(s => s.MaxConcurrentDownloads = 1);
        srv.AddFile("/m1.bin", 30_000); srv.AddFile("/m2.bin", 30_000);
        var pkg = rig.AddPackage("P", srv.Base + "/m1.bin", srv.Base + "/m2.bin");
        pkg.Items[0].StopMark = true;
        rig.Dm.Start();
        Assert.True(await Env.WaitFor(() => pkg.Items[0].State == DownloadState.Finished));
        await Task.Delay(800);
        Assert.False(rig.Dm.IsRunning);
        Assert.NotEqual(DownloadState.Finished, pkg.Items[1].State);
    }
}

public class GrabberTests
{
    [Fact]
    public async Task Direct_Link_Is_Probed_And_Packaged()
    {
        using var srv = new TestServer(); using var rig = new Rig();
        srv.Add("/dl/get", new FileSpec { Length = 4321, Disposition = "attachment; filename=\"Cool Movie.mkv\"" });
        var r = await rig.Grabber.AddAsync(new AddLinksRequest { Text = srv.Base + "/dl/get" });
        Assert.Equal(1, r.Added);
        var item = rig.Grabber.List.SnapshotItems().Single();
        Assert.Equal("Cool Movie.mkv", item.FileName);
        Assert.Equal(4321, item.TotalSize);
        Assert.Equal(Availability.Online, item.Availability);
        Assert.True(item.ResumeSupported);
        Assert.Equal("Cool Movie", item.Package!.Name);
        Assert.Equal(Path.Combine(rig.S.DownloadFolder, "Cool Movie"), item.Package.Folder);
    }

    [Fact]
    public async Task Duplicates_And_Offline_Are_Reported()
    {
        using var srv = new TestServer(); using var rig = new Rig();
        srv.AddFile("/a.zip", 100);
        var url = srv.Base + "/a.zip";
        var r1 = await rig.Grabber.AddAsync(new AddLinksRequest { Text = url + "\n" + url + "\n" + srv.Base + "/missing.zip" });
        Assert.Equal(2, r1.Added); Assert.Equal(1, r1.Offline);
        var r2 = await rig.Grabber.AddAsync(new AddLinksRequest { Text = url });
        Assert.Equal(0, r2.Added); Assert.Equal(1, r2.Duplicates);
        var off = rig.Grabber.List.SnapshotItems().Single(i => i.Availability == Availability.Offline);
        Assert.Equal(DownloadState.Offline, off.State);
        rig.Grabber.RemoveOffline();
        Assert.Equal(1, rig.Grabber.List.ItemCount);
    }

    [Fact]
    public async Task Multipart_Archives_Group_Together()
    {
        using var srv = new TestServer(); using var rig = new Rig();
        foreach (var n in new[] { "show.part1.rar", "show.part2.rar", "show.part3.rar", "other.zip" }) srv.AddFile("/" + n, 100);
        await rig.Grabber.AddAsync(new AddLinksRequest { Urls = new[] { "show.part1.rar", "show.part2.rar", "show.part3.rar", "other.zip" }.Select(n => srv.Base + "/" + n).ToList() });
        var pk = rig.Grabber.List.SnapshotPackages();
        Assert.Equal(2, pk.Length);
        Assert.Equal(3, pk.Single(p => p.Name == "show").Items.Count);
        Assert.Single(pk.Single(p => p.Name == "other").Items);
    }

    [Fact]
    public async Task Html_Page_Is_Crawled_For_Files()
    {
        using var srv = new TestServer(); using var rig = new Rig();
        srv.AddText("/page/index.html", @"<html><head><title>My &amp; Page</title></head><body>
            <a href=""/files/a.zip"">a</a> <a href='files/b.pdf'>b</a> <a href=""/about.html"">about</a>
            <img src=""/img/icon.png""> <a href=""/img/full.jpg"">full</a>
            <video><source src=""/media/v.mp4""></video>
            <script>var s = ""SRV/stream.m3u8"";</script>
            <a href=""mailto:x@y.z"">m</a> <a href=""javascript:void(0)"">j</a> <a href=""#top"">t</a>
            <a href=""/files/a.zip"">dup</a>
            </body></html>".Replace("SRV", srv.Base));
        foreach (var p in new[] { "/files/a.zip", "/page/files/b.pdf", "/img/full.jpg", "/media/v.mp4", "/img/icon.png" }) srv.AddFile(p, 777);
        srv.AddText("/stream.m3u8", "#EXTM3U\n#EXT-X-TARGETDURATION:4\n#EXTINF:4,\ns.ts\n#EXT-X-ENDLIST\n", "application/vnd.apple.mpegurl");
        srv.AddText("/about.html", "<html>about</html>");

        var r = await rig.Grabber.AddAsync(new AddLinksRequest { Text = srv.Base + "/page/index.html" });
        var items = rig.Grabber.List.SnapshotItems();
        var names = items.Select(i => i.FileName).OrderBy(x => x).ToArray();
        Assert.Equal(new[] { "a.zip", "b.pdf", "full.jpg", "stream.ts", "v.mp4" }, names);
        Assert.All(items, i => Assert.Equal("My & Page", i.Package!.Name));
        Assert.Equal(DownloadKind.Hls, items.Single(i => i.FileName == "stream.ts").Kind);
        Assert.Equal(srv.Base + "/page/index.html", items[0].SourceUrl);
        Assert.Equal(1, rig.Grabber.List.Packages.Count);
    }

    [Fact]
    public async Task Page_Without_Links_Is_Added_As_File()
    {
        using var srv = new TestServer(); using var rig = new Rig();
        srv.AddText("/plain.html", "<html><body>no links</body></html>");
        var r = await rig.Grabber.AddAsync(new AddLinksRequest { Text = srv.Base + "/plain.html" });
        Assert.Equal(1, r.Added);
        Assert.Equal("plain.html", rig.Grabber.List.SnapshotItems()[0].FileName);
        Assert.Equal(1, r.EmptyPages);
    }

    [Fact]
    public async Task Deep_Analysis_Can_Be_Disabled()
    {
        using var srv = new TestServer(); using var rig = new Rig();
        srv.AddText("/p.html", "<a href=\"/x.zip\">x</a>");
        srv.AddFile("/x.zip", 10);
        var r = await rig.Grabber.AddAsync(new AddLinksRequest { Text = srv.Base + "/p.html", DeepAnalyse = false });
        Assert.Equal("p.html", rig.Grabber.List.SnapshotItems().Single().FileName);
    }

    [Fact]
    public async Task Filters_Exclude_And_Whitelist()
    {
        using var srv = new TestServer(); using var rig = new Rig();
        foreach (var n in new[] { "a.jpg", "b.zip", "c.mp4" }) srv.AddFile("/" + n, 100);
        rig.S.LinkFilters.Add(new LinkFilterRule { Mode = FilterMode.Exclude, Conditions = { new RuleCondition { Field = RuleField.Extension, Op = RuleOp.Equals, Value = "jpg" } } });
        var urls = new[] { "a.jpg", "b.zip", "c.mp4" }.Select(n => srv.Base + "/" + n).ToList();
        var r = await rig.Grabber.AddAsync(new AddLinksRequest { Urls = urls });
        Assert.Equal(2, r.Added); Assert.Equal(1, r.Filtered);
        rig.Grabber.Clear();

        rig.S.LinkFilters.Clear();
        rig.S.LinkFilters.Add(new LinkFilterRule { Mode = FilterMode.IncludeOnly, Conditions = { new RuleCondition { Field = RuleField.Category, Op = RuleOp.Equals, Value = "Video" } } });
        var rig2 = rig.Grabber;
        var r2 = await rig2.AddAsync(new AddLinksRequest { Urls = urls });
        Assert.Equal(1, r2.Added); Assert.Equal(2, r2.Filtered);
        Assert.Equal("c.mp4", rig.Grabber.List.SnapshotItems().Single().FileName);
    }

    [Fact]
    public async Task Packagizer_Sets_Package_Folder_Priority()
    {
        using var srv = new TestServer(); using var rig = new Rig();
        srv.AddFile("/v.mp4", 100); srv.AddFile("/d.pdf", 100);
        var folder = Path.Combine(rig.Dir.Path, "special", "{category}");
        rig.S.Packagizer.Add(new PackagizerRule
        {
            Name = "videos", SetPackageName = "My Videos", SetFolder = folder, SetPriority = LinkPriority.Highest, SetPassword = "pw",
            Conditions = { new RuleCondition { Field = RuleField.Extension, Op = RuleOp.Equals, Value = "mp4" } }
        });
        await rig.Grabber.AddAsync(new AddLinksRequest { Urls = new[] { srv.Base + "/v.mp4", srv.Base + "/d.pdf" }.ToList() });
        var v = rig.Grabber.List.SnapshotItems().Single(i => i.FileName == "v.mp4");
        Assert.Equal("My Videos", v.Package!.Name);
        Assert.Equal(Path.Combine(rig.Dir.Path, "special", "Video"), v.Package.Folder);
        Assert.Equal(LinkPriority.Highest, v.Priority);
        Assert.Contains("pw", v.Package.Passwords);
        var d = rig.Grabber.List.SnapshotItems().Single(i => i.FileName == "d.pdf");
        Assert.Equal("d", d.Package!.Name);
    }

    [Fact]
    public async Task Explicit_Package_Name_And_Folder_Are_Used()
    {
        using var srv = new TestServer(); using var rig = new Rig();
        srv.AddFile("/a.bin", 10); srv.AddFile("/b.bin", 10);
        var target = rig.Dir.Sub("custom");
        await rig.Grabber.AddAsync(new AddLinksRequest { Urls = new[] { srv.Base + "/a.bin", srv.Base + "/b.bin" }.ToList(), PackageName = "Combined", Folder = target, Priority = LinkPriority.High, Comment = "hi" });
        var pkgs = rig.Grabber.List.SnapshotPackages();
        Assert.Single(pkgs);
        Assert.Equal("Combined", pkgs[0].Name); Assert.Equal(target, pkgs[0].Folder);
        Assert.Equal(2, pkgs[0].Items.Count);
        Assert.All(pkgs[0].Items, i => { Assert.Equal(LinkPriority.High, i.Priority); Assert.Equal("hi", i.Comment); });
    }

    [Fact]
    public async Task Confirm_Moves_Links_To_Downloads_Merging_Packages()
    {
        using var srv = new TestServer(); using var rig = new Rig();
        srv.AddFile("/s.part1.rar", 100); srv.AddFile("/s.part2.rar", 100);
        await rig.Grabber.AddAsync(new AddLinksRequest { Urls = { srv.Base + "/s.part1.rar" } });
        rig.Grabber.ConfirmItems(rig.Grabber.List.SnapshotItems(), start: false);
        Assert.Equal(0, rig.Grabber.List.ItemCount);
        Assert.Equal(1, rig.Dm.List.ItemCount);
        await rig.Grabber.AddAsync(new AddLinksRequest { Urls = { srv.Base + "/s.part2.rar" } });
        rig.Grabber.ConfirmItems(rig.Grabber.List.SnapshotItems(), start: false);
        Assert.Single(rig.Dm.List.SnapshotPackages());                  // merged into the existing package
        Assert.Equal(2, rig.Dm.List.ItemCount);
        Assert.False(rig.Dm.IsRunning);
    }

    [Fact]
    public async Task AutoConfirm_AutoStart_Downloads_Immediately()
    {
        using var srv = new TestServer(); using var rig = new Rig();
        srv.AddFile("/auto.bin", 12345);
        await rig.Grabber.AddAsync(new AddLinksRequest { Urls = { srv.Base + "/auto.bin" }, AutoConfirm = true, AutoStart = true });
        var item = rig.Dm.List.SnapshotItems().Single();
        Assert.True(await Env.WaitFor(() => item.State == DownloadState.Finished));
        Assert.True(FileSpec.VerifyFile(item.TargetPath!, 12345));
    }

    [Fact]
    public async Task Url_Credentials_Are_Extracted_And_Used()
    {
        using var srv = new TestServer(); using var rig = new Rig();
        var spec = srv.AddFile("/c.bin", 100);
        await rig.Grabber.AddAsync(new AddLinksRequest { Urls = { $"http://usr:pw%21@127.0.0.1:{srv.Port}/c.bin" } });
        var item = rig.Grabber.List.SnapshotItems().Single();
        Assert.Equal($"http://127.0.0.1:{srv.Port}/c.bin", item.Url);
        Assert.Equal("usr", item.AuthUser);
        Assert.Equal("pw!", item.GetAuthPassword());
        Assert.Equal("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("usr:pw!")), spec.LastAuth);
    }

    [Fact]
    public async Task Ftp_Link_Is_Recognised_Without_Probe()
    {
        using var rig = new Rig();
        await rig.Grabber.AddAsync(new AddLinksRequest { Text = "ftp://example.invalid/pub/file.iso" });
        var i = rig.Grabber.List.SnapshotItems().Single();
        Assert.Equal(DownloadKind.Ftp, i.Kind);
        Assert.Equal("file.iso", i.FileName);
    }

    [Fact]
    public async Task Recheck_Updates_Online_State()
    {
        using var srv = new TestServer(); using var rig = new Rig();
        var spec = srv.AddFile("/re.bin", 100);
        await rig.Grabber.AddAsync(new AddLinksRequest { Urls = { srv.Base + "/re.bin" } });
        var item = rig.Grabber.List.SnapshotItems().Single();
        srv.Files.Remove("/re.bin");
        await rig.Grabber.RecheckAsync(new[] { item });
        Assert.Equal(Availability.Offline, item.Availability);
        srv.Files["/re.bin"] = new FileSpec { Length = 555 };
        await rig.Grabber.RecheckAsync(new[] { item });
        Assert.Equal(Availability.Online, item.Availability);
        Assert.Equal(555, item.TotalSize);
    }

    [Fact]
    public async Task Folder_Watcher_Imports_Crawljob()
    {
        using var srv = new TestServer(); using var rig = new Rig(s => s.WatchFoldersEnabled = true);
        srv.AddFile("/w.bin", 100);
        var watch = rig.Dir.Sub("watch");
        rig.S.WatchFolders.Add(watch);
        File.WriteAllText(Path.Combine(watch, "job.crawljob"), "[{\"text\":\"" + srv.Base + "/w.bin\",\"packageName\":\"Watched\"}]");
        using var fw = new FolderWatcher(rig.S, rig.Grabber);
        Assert.Equal(1, await fw.PollAsync());
        Assert.True(await Env.WaitFor(() => rig.Grabber.List.ItemCount == 1));
        Assert.Equal("Watched", rig.Grabber.List.SnapshotItems()[0].Package!.Name);
        Assert.True(File.Exists(Path.Combine(watch, "job.crawljob.added")));
        Assert.False(File.Exists(Path.Combine(watch, "job.crawljob")));
    }
}
