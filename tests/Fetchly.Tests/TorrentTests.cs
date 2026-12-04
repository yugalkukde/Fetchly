using System.Net;
using System.Net.Sockets;
using Fetchly.Core;
using MonoTorrent;
using MonoTorrent.Client;
using Xunit;

namespace Fetchly.Tests;

/// <summary>A tiny local BitTorrent swarm: one seeder engine on loopback and helpers to build torrents.</summary>
public sealed class Swarm : IDisposable
{
    public ClientEngine Engine = null!;
    public TorrentManager Manager = null!;
    public Torrent Torrent = null!;
    public byte[] TorrentBytes = null!;
    public string TorrentPath = "";
    public int Port;
    public string SeedRoot = "";
    public Uri PeerUri => new($"ipv4://127.0.0.1:{Port}");

    public static int FreePort()
    {
        var t = new TcpListener(IPAddress.Loopback, 0); t.Start();
        int p = ((IPEndPoint)t.LocalEndpoint).Port; t.Stop(); return p;
    }

    public static long ByteAt(int salt, int fileIndex, long i) => FileSpec.At(i + salt + fileIndex * 7919L);

    public static void WriteFile(string path, long len, int salt, int fileIndex)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var fs = File.Create(path);
        var buf = new byte[64 * 1024];
        long pos = 0;
        while (pos < len)
        {
            int n = (int)Math.Min(buf.Length, len - pos);
            for (int i = 0; i < n; i++) buf[i] = (byte)ByteAt(salt, fileIndex, pos + i);
            fs.Write(buf, 0, n);
            pos += n;
        }
    }

    public static bool VerifyFile(string path, long len, int salt, int fileIndex)
    {
        var fi = new FileInfo(path);
        if (!fi.Exists || fi.Length != len) return false;
        using var fs = File.OpenRead(path);
        var buf = new byte[64 * 1024];
        long pos = 0; int n;
        while ((n = fs.Read(buf, 0, buf.Length)) > 0)
        {
            for (int i = 0; i < n; i++) if (buf[i] != (byte)ByteAt(salt, fileIndex, pos + i)) return false;
            pos += n;
        }
        return true;
    }

    /// <summary>Single file → torrent named after the file. Several files → torrent with a root folder called <paramref name="name"/>.</summary>
    public static async Task<Swarm> CreateAsync(TempDir dir, string name, (string rel, long len)[] files, int salt, int uploadLimit = 0, bool seed = true)
    {
        var sw = new Swarm { SeedRoot = dir.Sub("seed-" + Guid.NewGuid().ToString("N")[..6]) };
        string source;
        if (files.Length == 1)
        {
            source = Path.Combine(sw.SeedRoot, name);
            WriteFile(source, files[0].len, salt, 0);
        }
        else
        {
            source = Path.Combine(sw.SeedRoot, name);
            for (int i = 0; i < files.Length; i++) WriteFile(Path.Combine(source, files[i].rel), files[i].len, salt, i);
        }
        var dict = await new TorrentCreator().CreateAsync(new TorrentFileSource(source));
        sw.TorrentBytes = dict.Encode();
        sw.Torrent = Torrent.Load(sw.TorrentBytes);
        sw.TorrentPath = Path.Combine(dir.Path, name + "-" + Guid.NewGuid().ToString("N")[..6] + ".torrent");
        File.WriteAllBytes(sw.TorrentPath, sw.TorrentBytes);
        if (!seed) return sw;

        sw.Port = FreePort();
        sw.Engine = MakeEngine(dir.Sub("seeder-cache-" + sw.Port), sw.Port, uploadLimit);
        sw.Manager = await sw.Engine.AddAsync(sw.Torrent, sw.SeedRoot, NoDiscovery());
        await sw.Manager.StartAsync();
        Assert.True(await Env.WaitFor(() => sw.Manager.State == TorrentState.Seeding, 30000), "seeder did not reach Seeding, state " + sw.Manager.State);
        return sw;
    }

    public static TorrentSettings NoDiscovery() => new TorrentSettingsBuilder { AllowDht = false, AllowPeerExchange = false }.ToSettings();

    public static ClientEngine MakeEngine(string cache, int port, int uploadLimit = 0)
    {
        var b = new EngineSettingsBuilder
        {
            CacheDirectory = cache,
            AutoSaveLoadFastResume = false,
            AutoSaveLoadMagnetLinkMetadata = false,
            AutoSaveLoadDhtCache = false,
            AllowPortForwarding = false,
            AllowLocalPeerDiscovery = false,
            DhtEndPoint = null,
            MaximumUploadRate = uploadLimit,
            ListenEndPoints = new Dictionary<string, IPEndPoint> { ["ipv4"] = new IPEndPoint(IPAddress.Loopback, port) }
        };
        return new ClientEngine(b.ToSettings());
    }

    public void Dispose()
    {
        try { Engine?.StopAllAsync(TimeSpan.FromSeconds(5)).Wait(TimeSpan.FromSeconds(10)); } catch { }
        try { Engine?.Dispose(); } catch { }
    }
}

public class TorrentTests
{
    private static AppSettings Cfg(int port, Action<AppSettings>? tweak = null) => Env.Settings(s =>
    {
        s.TorrentListenPort = port; s.TorrentBindAddress = "127.0.0.1";
        s.TorrentDht = false; s.TorrentPex = false; s.TorrentLocalDiscovery = false; s.TorrentPortForwarding = false;
        s.TorrentSeedMode = SeedMode.Never;
        tweak?.Invoke(s);
    });

    private static DownloadItem ItemFor(Swarm sw, bool withFile = true) => new()
    {
        Url = TorrentLinks.MagnetFor(sw.Torrent.InfoHashes, sw.Torrent.Name),
        Kind = DownloadKind.Torrent,
        TorrentFilePath = withFile ? sw.TorrentPath : null
    };

    private static (TorrentDownloadJob job, JobContext ctx) MakeJob(DownloadItem item, string folder, HttpClientProvider http, AppSettings s, TorrentService svc, bool seedOnly = false)
    {
        var ctx = Env.Ctx(item, folder, http, b => { b.Settings = s; b.Torrent = svc; });
        return (new TorrentDownloadJob(ctx) { SeedOnly = seedOnly }, ctx);
    }

    // ----------------------------------------------------------------- pure policy

    [Theory]
    [InlineData(SeedMode.Never, 0, 0, true)]
    [InlineData(SeedMode.Forever, 99, 99999, false)]
    [InlineData(SeedMode.Ratio, 0.9, 99999, false)]
    [InlineData(SeedMode.Ratio, 1.0, 0, true)]
    [InlineData(SeedMode.Time, 5, 59 * 60, false)]
    [InlineData(SeedMode.Time, 0, 60 * 60, true)]
    [InlineData(SeedMode.RatioOrTime, 1.0, 10, true)]
    [InlineData(SeedMode.RatioOrTime, 0.1, 3600, true)]
    [InlineData(SeedMode.RatioOrTime, 0.1, 10, false)]
    [InlineData(SeedMode.RatioAndTime, 1.0, 10, false)]
    [InlineData(SeedMode.RatioAndTime, 1.0, 3600, true)]
    public void Seed_Goal_Evaluation(SeedMode mode, double ratio, double seconds, bool reached)
        => Assert.Equal(reached, TorrentSeedPolicy.IsReached(new SeedGoal(mode, 1.0, 60), ratio, seconds));

    [Fact]
    public void Seed_Goal_Item_Overrides_Win_Over_Settings()
    {
        var s = new AppSettings { TorrentSeedMode = SeedMode.Ratio, TorrentSeedRatio = 2, TorrentSeedMinutes = 30 };
        var item = new DownloadItem();
        Assert.Equal(new SeedGoal(SeedMode.Ratio, 2, 30), TorrentSeedPolicy.Resolve(s, item));
        item.SeedModeOverride = SeedMode.Time; item.SeedMinutesOverride = 5; item.SeedRatioOverride = 0.5;
        Assert.Equal(new SeedGoal(SeedMode.Time, 0.5, 5), TorrentSeedPolicy.Resolve(s, item));
        Assert.Contains("5 min", TorrentSeedPolicy.Resolve(s, item).ToString());
    }

    [Fact]
    public void Torrent_Settings_Are_Clamped_And_Persisted()
    {
        using var d = new TempDir();
        var path = Path.Combine(d.Path, "s.json");
        using (var st = new SettingsStore(path))
        {
            st.Settings.TorrentListenPort = 99999;
            st.Settings.TorrentSeedRatio = 2.5;
            st.Settings.TorrentSeedMinutes = 0;
            st.Settings.TorrentSeedMode = SeedMode.RatioAndTime;
            st.Settings.TorrentUploadLimitKB = 300;
            st.Settings.TorrentEncryption = TorrentEncryptionMode.Require;
            st.Settings.TorrentExtraTrackers.Add("udp://tracker.example:80/announce");
            Assert.Equal(65535, st.Settings.TorrentListenPort);
            Assert.Equal(1, st.Settings.TorrentSeedMinutes);
            st.SaveNow();
        }
        using var st2 = new SettingsStore(path);
        Assert.Equal(2.5, st2.Settings.TorrentSeedRatio);
        Assert.Equal(SeedMode.RatioAndTime, st2.Settings.TorrentSeedMode);
        Assert.Equal(300, st2.Settings.TorrentUploadLimitKB);
        Assert.Equal(TorrentEncryptionMode.Require, st2.Settings.TorrentEncryption);
        Assert.Single(st2.Settings.TorrentExtraTrackers);
    }

    // ----------------------------------------------------------------- links

    [Fact]
    public void Magnet_Links_Are_Found_In_Text_And_Html()
    {
        const string hash = "c12fe1c06bba254a9dc9f519b335aa7c1367a88a";
        var urls = LinkParser.ExtractUrls($"get magnet:?xt=urn:btih:{hash}&dn=Test+File&tr=udp%3A%2F%2Ft.example%3A80 and <a href=\"magnet:?xt=urn:btih:{hash.Replace('c', 'd')}&amp;dn=Other\">x</a>. also https://a.com/f.zip");
        Assert.Equal(3, urls.Count);
        Assert.StartsWith("magnet:?xt=urn:btih:" + hash, urls[0]);
        Assert.Contains("&dn=Other", urls[1]);
        Assert.Null(LinkParser.Normalize("magnet:?dn=nohash", out _, out _));
    }

    [Fact]
    public async Task Grabber_Adds_Magnet_Torrent_File_And_Detects_Duplicates()
    {
        using var rig = new Rig();
        using var sw = await Swarm.CreateAsync(rig.Dir, "linktest.bin", new[] { ("linktest.bin", 200_000L) }, 11, seed: false);
        var magnet = TorrentLinks.MagnetFor(sw.Torrent.InfoHashes, "Magnet Name");

        var r1 = await rig.Grabber.AddAsync(new AddLinksRequest { Text = magnet });
        Assert.Equal(1, r1.Added);
        var item = rig.Grabber.List.SnapshotItems().Single();
        Assert.Equal(DownloadKind.Torrent, item.Kind);
        Assert.Equal("Magnet Name", item.FileName);
        Assert.Equal("BitTorrent", item.Host);
        Assert.Equal("Magnet Name", item.Package!.Name);
        Assert.Equal(rig.S.DownloadFolder, item.Package.Folder);          // no extra sub-folder: torrents bring their own

        // the same torrent as a local .torrent file is a duplicate of the magnet link
        var r2 = await rig.Grabber.AddAsync(new AddLinksRequest { TorrentFiles = { sw.TorrentPath } });
        Assert.Equal(0, r2.Added); Assert.Equal(1, r2.Duplicates);

        // a different torrent file is added with its real name and size
        using var other = await Swarm.CreateAsync(rig.Dir, "other.bin", new[] { ("other.bin", 123_456L) }, 12, seed: false);
        var r3 = await rig.Grabber.AddAsync(new AddLinksRequest { TorrentFiles = { other.TorrentPath } });
        Assert.Equal(1, r3.Added);
        var oi = rig.Grabber.List.SnapshotItems().Single(i => i.FileName == "other.bin");
        Assert.Equal(123_456, oi.TotalSize);
        Assert.True(File.Exists(oi.TorrentFilePath));
        Assert.Equal(Availability.Online, oi.Availability);

        // invalid files are reported, not thrown
        var bad = Path.Combine(rig.Dir.Path, "bad.torrent"); File.WriteAllText(bad, "not a torrent");
        var r4 = await rig.Grabber.AddAsync(new AddLinksRequest { TorrentFiles = { bad } });
        Assert.Equal(0, r4.Added); Assert.Equal(1, r4.Offline);
    }

    [Fact]
    public async Task Grabber_Fetches_Torrent_From_Http_Url()
    {
        using var srv = new TestServer(); using var rig = new Rig();
        using var sw = await Swarm.CreateAsync(rig.Dir, "web.bin", new[] { ("web.bin", 150_000L) }, 13, seed: false);
        srv.Add("/dl/web.torrent", new FileSpec { Content = sw.TorrentBytes, Length = sw.TorrentBytes.Length, ContentType = "application/x-bittorrent" });
        var r = await rig.Grabber.AddAsync(new AddLinksRequest { Urls = { srv.Base + "/dl/web.torrent" } });
        Assert.Equal(1, r.Added);
        var item = rig.Grabber.List.SnapshotItems().Single();
        Assert.Equal(DownloadKind.Torrent, item.Kind);
        Assert.Equal("web.bin", item.FileName);
        Assert.Equal(150_000, item.TotalSize);
        Assert.Equal(TorrentLinks.HashKey(sw.Torrent.InfoHashes), item.InfoHash);
    }

    [Fact]
    public void Html_Page_Magnet_Links_Are_Collected()
    {
        var links = LinkGrabber.ExtractLinksFromHtml("<a href=\"magnet:?xt=urn:btih:c12fe1c06bba254a9dc9f519b335aa7c1367a88a&amp;dn=Page\">m</a><a href=\"/f.torrent\">t</a>", new Uri("http://h/p/"));
        Assert.Equal(2, links.Count);
        Assert.Contains(links, l => l.StartsWith("magnet:?xt=urn:btih:"));
        Assert.Contains("http://h/f.torrent", links);
    }

    // ----------------------------------------------------------------- real transfers over loopback

    [Fact]
    public async Task Torrent_File_Downloads_From_A_Local_Peer()
    {
        using var dir = new TempDir(); AppPaths.Override(dir.Path);
        using var sw = await Swarm.CreateAsync(dir, "payload.bin", new[] { ("payload.bin", 3_000_000L) }, 21);
        var s = Cfg(Swarm.FreePort());
        using var svc = new TorrentService(s); svc.ExtraPeers.Add(sw.PeerUri);
        using var http = new HttpClientProvider(s);
        var item = ItemFor(sw);
        var dl = dir.Sub("dl");
        var (job, _) = MakeJob(item, dl, http, s, svc);
        bool completed = false; job.PayloadCompleted += () => completed = true;
        var res = await job.RunAsync(CancellationToken.None);
        Assert.Equal(JobOutcome.Completed, res.Outcome);
        Assert.True(completed);
        Assert.True(Swarm.VerifyFile(Path.Combine(dl, "payload.bin"), 3_000_000, 21, 0));
        Assert.Equal(3_000_000, item.TotalSize);
        Assert.Equal("payload.bin", item.FileName);
        Assert.Equal(Path.Combine(dl, "payload.bin"), item.TargetPath);
        Assert.True(item.SeedingComplete);                       // goal "never seed"
        Assert.Equal(0, svc.ActiveCount);                         // torrent was released from the engine
    }

    [Fact]
    public async Task Magnet_Link_Fetches_Metadata_From_Peer_And_Downloads()
    {
        using var dir = new TempDir(); AppPaths.Override(dir.Path);
        using var sw = await Swarm.CreateAsync(dir, "magnet-payload.bin", new[] { ("magnet-payload.bin", 1_500_000L) }, 22);
        var s = Cfg(Swarm.FreePort(), x => x.TorrentExtraPeers.Add($"localhost:{sw.Port}"));      // peers can come from the settings (host:port)
        using var svc = new TorrentService(s);
        using var http = new HttpClientProvider(s);
        var item = ItemFor(sw, withFile: false);
        var dl = dir.Sub("dl");
        var (job, _) = MakeJob(item, dl, http, s, svc);
        var res = await job.RunAsync(CancellationToken.None);
        Assert.Equal(JobOutcome.Completed, res.Outcome);
        Assert.True(Swarm.VerifyFile(Path.Combine(dl, "magnet-payload.bin"), 1_500_000, 22, 0));
        Assert.Equal("magnet-payload.bin", item.FileName);
        Assert.Equal(1_500_000, item.TotalSize);
    }

    [Fact]
    public async Task Multi_File_Torrent_Respects_File_Selection()
    {
        using var dir = new TempDir(); AppPaths.Override(dir.Path);
        using var sw = await Swarm.CreateAsync(dir, "pack", new[] { ("a.bin", 800_000L), ("sub/b.bin", 900_000L), ("c.bin", 400_000L) }, 23);
        var s = Cfg(Swarm.FreePort());
        using var svc = new TorrentService(s); svc.ExtraPeers.Add(sw.PeerUri);
        using var http = new HttpClientProvider(s);
        var item = ItemFor(sw);
        item.TorrentSkippedFiles.Add(sw.Torrent.Files.ToList().FindIndex(f => f.Path.EndsWith("b.bin")));   // skip sub/b.bin (index depends on the creator's file order)
        var dl = dir.Sub("dl");
        var (job, _) = MakeJob(item, dl, http, s, svc);
        var res = await job.RunAsync(CancellationToken.None);
        Assert.Equal(JobOutcome.Completed, res.Outcome);
        Assert.Equal(1_200_000, item.TotalSize);                  // only the selected files count
        Assert.Equal(Path.Combine(dl, "pack"), item.TargetPath);
        Assert.True(Swarm.VerifyFile(Path.Combine(dl, "pack", "a.bin"), 800_000, 23, 0));
        Assert.True(Swarm.VerifyFile(Path.Combine(dl, "pack", "c.bin"), 400_000, 23, 2));
        Assert.False(Swarm.VerifyFile(Path.Combine(dl, "pack", "sub", "b.bin"), 900_000, 23, 1));
    }

    [Fact]
    public async Task Existing_Partial_Data_Is_Verified_And_Completed()
    {
        using var dir = new TempDir(); AppPaths.Override(dir.Path);
        const long size = 4_000_000;
        using var sw = await Swarm.CreateAsync(dir, "slow.bin", new[] { ("slow.bin", size) }, 24);
        var s = Cfg(Swarm.FreePort());
        using var svc = new TorrentService(s); svc.ExtraPeers.Add(sw.PeerUri);
        using var http = new HttpClientProvider(s);
        var item = ItemFor(sw);
        var dl = dir.Sub("dl");
        // a previous (interrupted) session left the first half on disk, the rest is zeros
        var path = Path.Combine(dl, "slow.bin");
        Swarm.WriteFile(path, size, 24, 0);
        using (var fs = new FileStream(path, FileMode.Open, FileAccess.Write))
        {
            fs.Seek(size / 2, SeekOrigin.Begin);
            fs.Write(new byte[size / 2]);
        }
        Assert.False(Swarm.VerifyFile(path, size, 24, 0));
        var (job, _) = MakeJob(item, dl, http, s, svc);
        var res = await job.RunAsync(CancellationToken.None);
        Assert.Equal(JobOutcome.Completed, res.Outcome);
        Assert.True(Swarm.VerifyFile(path, size, 24, 0));
    }

    [Fact]
    public async Task Stopping_A_Torrent_Without_Peers_Releases_It()
    {
        using var dir = new TempDir(); AppPaths.Override(dir.Path);
        using var sw = await Swarm.CreateAsync(dir, "nopeers.bin", new[] { ("nopeers.bin", 300_000L) }, 29, seed: false);
        var s = Cfg(Swarm.FreePort());
        using var svc = new TorrentService(s);                      // no peers, no trackers, no DHT
        using var http = new HttpClientProvider(s);
        var item = ItemFor(sw);
        var (job, _) = MakeJob(item, dir.Sub("dl"), http, s, svc);
        using var cts = new CancellationTokenSource();
        var t = job.RunAsync(cts.Token);
        Assert.True(await Env.WaitFor(() => item.Detail != null && item.Detail.StartsWith("Downloading"), 10000), "detail: " + item.Detail);
        Assert.Equal(1, svc.ActiveCount);
        cts.Cancel();
        Assert.Equal(JobOutcome.Stopped, (await t).Outcome);
        Assert.Equal(0, svc.ActiveCount);
        Assert.Equal(0, job.BytesDone);
    }

    [Fact]
    public async Task Seeding_Continues_Until_Ratio_Goal_Is_Reached()
    {
        using var dir = new TempDir(); AppPaths.Override(dir.Path);
        const long size = 2_000_000;
        using var sw = await Swarm.CreateAsync(dir, "ratio.bin", new[] { ("ratio.bin", size) }, 25);
        int port = Swarm.FreePort();
        var s = Cfg(port, x => { x.TorrentSeedMode = SeedMode.Ratio; x.TorrentSeedRatio = 1.0; });
        using var svc = new TorrentService(s); svc.ExtraPeers.Add(sw.PeerUri);
        using var http = new HttpClientProvider(s);
        var item = ItemFor(sw);
        var (job, _) = MakeJob(item, dir.Sub("dl"), http, s, svc);
        var payload = new TaskCompletionSource();
        job.PayloadCompleted += () => payload.TrySetResult();
        var jobTask = job.RunAsync(CancellationToken.None);
        await payload.Task.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(await Env.WaitFor(() => job.IsSeeding, 5000));

        // the original seeder disappears; a second client can only get the data from us
        await sw.Engine.StopAllAsync();
        using var l2 = Swarm.MakeEngine(dir.Sub("l2-cache"), Swarm.FreePort());
        var m2 = await l2.AddAsync(sw.Torrent, dir.Sub("l2-data"), Swarm.NoDiscovery());
        await m2.StartAsync();
        await m2.AddPeerAsync(new PeerInfo(new Uri($"ipv4://127.0.0.1:{port}")));

        var finished = await Task.WhenAny(jobTask, Task.Delay(60000));
        Assert.Same(jobTask, finished);
        var res = await jobTask;
        Assert.Equal(JobOutcome.Completed, res.Outcome);
        Assert.True(item.SeedingComplete);
        Assert.True(item.TorrentUploaded >= size, $"uploaded {item.TorrentUploaded}");
        Assert.True(Swarm.VerifyFile(Path.Combine(dir.Path, "l2-data", "ratio.bin"), size, 25, 0));
        Assert.False(item.IsSeeding);
    }

    [Fact]
    public async Task Seeding_Stops_After_Time_Goal()
    {
        using var dir = new TempDir(); AppPaths.Override(dir.Path);
        using var sw = await Swarm.CreateAsync(dir, "time.bin", new[] { ("time.bin", 500_000L) }, 26);
        var s = Cfg(Swarm.FreePort());
        using var svc = new TorrentService(s); svc.ExtraPeers.Add(sw.PeerUri);
        using var http = new HttpClientProvider(s);
        var item = ItemFor(sw);
        item.SeedModeOverride = SeedMode.Time; item.SeedMinutesOverride = 0.05;      // 3 seconds
        var (job, _) = MakeJob(item, dir.Sub("dl"), http, s, svc);
        var sw2 = System.Diagnostics.Stopwatch.StartNew();
        var seedingStart = TimeSpan.Zero;
        job.PayloadCompleted += () => seedingStart = sw2.Elapsed;
        var res = await job.RunAsync(CancellationToken.None);
        Assert.Equal(JobOutcome.Completed, res.Outcome);
        Assert.True(sw2.Elapsed - seedingStart >= TimeSpan.FromSeconds(2.5), "seeded for " + (sw2.Elapsed - seedingStart));
        Assert.True(item.SeedSeconds >= 2);
        Assert.True(item.SeedingComplete);
    }

    [Fact]
    public async Task Stopping_While_Seeding_Is_A_Normal_Stop()
    {
        using var dir = new TempDir(); AppPaths.Override(dir.Path);
        using var sw = await Swarm.CreateAsync(dir, "forever.bin", new[] { ("forever.bin", 400_000L) }, 27);
        var s = Cfg(Swarm.FreePort(), x => x.TorrentSeedMode = SeedMode.Forever);
        using var svc = new TorrentService(s); svc.ExtraPeers.Add(sw.PeerUri);
        using var http = new HttpClientProvider(s);
        var item = ItemFor(sw);
        var (job, _) = MakeJob(item, dir.Sub("dl"), http, s, svc);
        using var cts = new CancellationTokenSource();
        var t = job.RunAsync(cts.Token);
        Assert.True(await Env.WaitFor(() => job.IsSeeding && item.IsSeeding, 30000));
        Assert.Contains("seeding", item.Detail);
        cts.Cancel();
        Assert.Equal(JobOutcome.Stopped, (await t).Outcome);
        Assert.False(item.IsSeeding);
        Assert.Equal(0, item.UploadSpeed);
        Assert.False(item.SeedingComplete);                       // may be resumed later
    }

    [Fact]
    public async Task Seed_Only_Job_Resumes_Seeding_And_Rejects_Missing_Files()
    {
        using var dir = new TempDir(); AppPaths.Override(dir.Path);
        using var sw = await Swarm.CreateAsync(dir, "again.bin", new[] { ("again.bin", 700_000L) }, 28);
        var s = Cfg(Swarm.FreePort(), x => x.TorrentSeedMode = SeedMode.Forever);
        using var svc = new TorrentService(s); svc.ExtraPeers.Add(sw.PeerUri);
        using var http = new HttpClientProvider(s);
        var dl = dir.Sub("dl");
        var item = ItemFor(sw);
        var (job, _) = MakeJob(item, dl, http, s, svc);
        using var cts = new CancellationTokenSource();
        var t = job.RunAsync(cts.Token);
        Assert.True(await Env.WaitFor(() => job.IsSeeding, 30000));
        cts.Cancel(); await t;

        // data is complete on disk: a new seed-only job verifies it and seeds again without downloading
        item.State = DownloadState.Finished;
        var (seedJob, _) = MakeJob(item, dl, http, s, svc, seedOnly: true);
        using var cts2 = new CancellationTokenSource();
        var t2 = seedJob.RunAsync(cts2.Token);
        Assert.True(await Env.WaitFor(() => seedJob.IsSeeding, 30000));
        cts2.Cancel();
        Assert.Equal(JobOutcome.Stopped, (await t2).Outcome);

        // delete the data: seeding must fail instead of silently downloading again
        File.Delete(Path.Combine(dl, "again.bin"));
        var (bad, _) = MakeJob(item, dl, http, s, svc, seedOnly: true);
        var res = await bad.RunAsync(CancellationToken.None);
        Assert.Equal(JobOutcome.Failed, res.Outcome);
        Assert.Contains("missing", res.Error);
    }

    // ----------------------------------------------------------------- manager integration

    [Fact]
    public async Task Manager_Marks_Torrent_Finished_While_It_Keeps_Seeding()
    {
        using var srcDir = new TempDir();
        int port = Swarm.FreePort();
        using var rig = new Rig(s =>
        {
            s.TorrentListenPort = port; s.TorrentBindAddress = "127.0.0.1"; s.TorrentDht = false; s.TorrentPex = false;
            s.TorrentLocalDiscovery = false; s.TorrentPortForwarding = false; s.TorrentSeedMode = SeedMode.Forever;
        });
        using var sw = await Swarm.CreateAsync(rig.Dir, "managed.bin", new[] { ("managed.bin", 1_000_000L) }, 31);
        rig.Dm.Torrents.ExtraPeers.Add(sw.PeerUri);
        var pkg = new DownloadPackage { Name = "managed.bin", Folder = rig.Dir.Sub("tdl") };
        var item = new DownloadItem { Url = TorrentLinks.MagnetFor(sw.Torrent.InfoHashes, "managed.bin"), Kind = DownloadKind.Torrent, TorrentFilePath = sw.TorrentPath };
        rig.Dm.List.AddItem(pkg, item);
        rig.Dm.Start();

        Assert.True(await Env.WaitFor(() => item.State == DownloadState.Finished && rig.Dm.SeedingCount == 1, 40000), $"state {item.State}, seeding {rig.Dm.SeedingCount}");
        Assert.Equal(0, rig.Dm.RunningCount);                     // seeding does not hold a download slot
        Assert.True(await Env.WaitFor(() => rig.QueueFinished == 1));  // queue completes although the torrent is still uploading
        Assert.True(Swarm.VerifyFile(Path.Combine(pkg.Folder, "managed.bin"), 1_000_000, 31, 0));
        Assert.Single(rig.Dm.History.Entries);
        Assert.Contains("seeding", item.StatusText);

        rig.Dm.Stop();
        Assert.True(await Env.WaitFor(() => rig.Dm.SeedingCount == 0, 15000));
        Assert.Equal(DownloadState.Finished, item.State);         // stopping the seed does not un-finish the download
        Assert.False(item.SeedingComplete);

        // starting the queue again resumes seeding
        rig.Dm.Start();
        Assert.True(await Env.WaitFor(() => rig.Dm.SeedingCount == 1, 30000));
        rig.Dm.StopSeeding(new[] { item });
        Assert.True(await Env.WaitFor(() => rig.Dm.SeedingCount == 0, 15000));
        Assert.True(item.SeedingComplete);
        rig.Dm.Start();
        await Task.Delay(1500);
        Assert.Equal(0, rig.Dm.SeedingCount);                     // an ended seed is not resumed automatically
    }

    [Fact]
    public async Task Manager_Reset_Deletes_Torrent_Data_And_Counters()
    {
        using var rig = new Rig(s =>
        {
            s.TorrentListenPort = Swarm.FreePort(); s.TorrentBindAddress = "127.0.0.1"; s.TorrentDht = false; s.TorrentPex = false;
            s.TorrentLocalDiscovery = false; s.TorrentPortForwarding = false; s.TorrentSeedMode = SeedMode.Never;
        });
        using var sw = await Swarm.CreateAsync(rig.Dir, "reset", new[] { ("one.bin", 300_000L), ("two.bin", 300_000L) }, 32);
        rig.Dm.Torrents.ExtraPeers.Add(sw.PeerUri);
        var pkg = new DownloadPackage { Name = "reset", Folder = rig.Dir.Sub("rdl") };
        var item = new DownloadItem { Url = TorrentLinks.MagnetFor(sw.Torrent.InfoHashes, "reset"), Kind = DownloadKind.Torrent, TorrentFilePath = sw.TorrentPath };
        rig.Dm.List.AddItem(pkg, item);
        rig.Dm.Start();
        Assert.True(await Env.WaitFor(() => item.State == DownloadState.Finished, 40000));
        var dataDir = Path.Combine(pkg.Folder, "reset");
        Assert.True(Directory.Exists(dataDir));
        item.TorrentUploaded = 12345; item.SeedSeconds = 99;

        await rig.Dm.ResetItemsAsync(new[] { item });
        Assert.False(Directory.Exists(dataDir));
        Assert.Equal(0, item.TorrentUploaded);
        Assert.Equal(0, item.SeedSeconds);
        Assert.Equal(DownloadState.Queued, item.State);
    }
}
