using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Fetchly.Core;
using Xunit;

namespace Fetchly.Tests;

public class ParserTests
{
    [Theory]
    [InlineData("attachment; filename=\"a b.txt\"", "a b.txt")]
    [InlineData("attachment; filename=plain.zip", "plain.zip")]
    [InlineData("attachment; filename*=UTF-8''%e2%82%ac%20rates.txt", "€ rates.txt")]
    [InlineData("attachment; filename=\"fallback.txt\"; filename*=UTF-8''real%20name.txt", "real name.txt")]
    [InlineData("attachment; filename=\"=?UTF-8?B?w7xtbGF1dC50eHQ=?=\"", "ümlaut.txt")]
    [InlineData("attachment; filename=\"C:\\dir\\win.txt\"", "C:\\dir\\win.txt")]
    [InlineData("inline", null)]
    public void ContentDisposition(string header, string? expected)
        => Assert.Equal(expected, ContentDispositionParser.ParseFileName(header));

    [Fact]
    public void Extract_Urls_Trims_Punctuation_And_Dedupes()
    {
        var text = "see https://a.com/x.zip, and (https://b.org/f(1).rar) also \"http://c.net/p.pdf\". again https://a.com/x.zip www.d.io/z.7z ftp://e.org/a.bin!";
        var urls = LinkParser.ExtractUrls(text);
        Assert.Equal(new[] { "https://a.com/x.zip", "https://b.org/f(1).rar", "http://c.net/p.pdf", "http://www.d.io/z.7z", "ftp://e.org/a.bin" }, urls);
    }

    [Fact]
    public void Extract_Urls_From_Html_Decodes_Entities()
    {
        var urls = LinkParser.ExtractUrls("<a href=\"https://x.com/d?a=1&amp;b=2\">dl</a>");
        Assert.Equal(new[] { "https://x.com/d?a=1&b=2" }, urls);
    }

    [Fact]
    public void Normalize_Moves_Credentials_And_Rejects_Bad_Schemes()
    {
        var n = LinkParser.Normalize("http://us%40er:p%3Aw@Example.COM/a b.zip", out var u, out var p);
        Assert.Equal("http://example.com/a%20b.zip", n);
        Assert.Equal("us@er", u); Assert.Equal("p:w", p);
        Assert.Null(LinkParser.Normalize("file:///c:/x", out _, out _));
        Assert.Null(LinkParser.Normalize("javascript:alert(1)", out _, out _));
        Assert.Null(LinkParser.Normalize("not a url", out _, out _));
    }

    [Theory]
    [InlineData("Movie.part1.rar", "movie")]
    [InlineData("Movie.part02.rar", "movie")]
    [InlineData("movie.r00", "movie")]
    [InlineData("Movie.rar", "movie")]
    [InlineData("data.7z.001", "data")]
    [InlineData("Show.S01E01.1080p.mkv", "show s01e01 1080p")]
    [InlineData("archive.tar.gz", "archive")]
    public void Package_GroupKey(string file, string key) => Assert.Equal(key, ArchiveNaming.GroupKey(file));

    [Fact]
    public void Archive_First_Volume_Detection()
    {
        var parts = new[] { "a.part1.rar", "a.part2.rar", "a.part3.rar" };
        Assert.True(Extractor.IsFirstVolume("a.part1.rar", parts));
        Assert.False(Extractor.IsFirstVolume("a.part2.rar", parts));
        Assert.True(Extractor.IsFirstVolume("b.part001.rar", new[] { "b.part001.rar" }));
        Assert.True(Extractor.IsFirstVolume("c.rar", new[] { "c.rar", "c.r00", "c.r01" }));
        Assert.False(Extractor.IsFirstVolume("c.r00", new[] { "c.rar", "c.r00" }));
        Assert.True(Extractor.IsFirstVolume("d.zip", new[] { "d.zip" }));
        Assert.True(Extractor.IsFirstVolume("e.7z.001", new[] { "e.7z.001", "e.7z.002" }));
        Assert.False(Extractor.IsFirstVolume("e.7z.002", new[] { "e.7z.001", "e.7z.002" }));
        Assert.Equal(Extractor.ArchiveKey(Path.Combine("x", "a.part1.rar")), Extractor.ArchiveKey(Path.Combine("x", "a.part2.rar")));
        Assert.Equal(Extractor.ArchiveKey(Path.Combine("x", "c.rar")), Extractor.ArchiveKey(Path.Combine("x", "c.r01")));
    }

    [Fact]
    public void FileName_Sanitize()
    {
        Assert.Equal("evil.txt", FileNameUtil.Sanitize("..\\..\\evil.txt"));
        Assert.Equal("evil.txt", FileNameUtil.Sanitize("../../evil.txt"));
        Assert.Equal("_CON.txt", FileNameUtil.Sanitize("CON.txt"));
        Assert.Equal("a_b_c.txt", FileNameUtil.Sanitize("a:b*c.txt"));
        Assert.Equal("download", FileNameUtil.Sanitize("   "));
        Assert.Equal("download", FileNameUtil.Sanitize("..."));
        Assert.True(FileNameUtil.Sanitize(new string('x', 400) + ".mp4").Length <= 180);
        Assert.EndsWith(".mp4", FileNameUtil.Sanitize(new string('x', 400) + ".mp4"));
        Assert.Equal("file.txt", FileNameUtil.Sanitize("file.txt. "));
    }

    [Fact]
    public void FileName_FromUri()
    {
        Assert.Equal("a b.zip", FileNameUtil.FromUri(new Uri("http://h/p/a%20b.zip?x=1")));
        Assert.Equal("report.pdf", FileNameUtil.FromUri(new Uri("http://h/get?filename=report.pdf")));
        Assert.Equal("h", FileNameUtil.FromUri(new Uri("http://h/")));
    }

    [Fact]
    public void MakeUnique_Handles_Double_Extension()
    {
        using var d = new TempDir();
        File.WriteAllText(Path.Combine(d.Path, "a.tar.gz"), "x");
        Assert.Equal("a (1).tar.gz", FileNameUtil.MakeUnique(d.Path, "a.tar.gz"));
        File.WriteAllText(Path.Combine(d.Path, "b.zip.part"), "x");          // a pending download also blocks the name
        Assert.Equal("b (1).zip", FileNameUtil.MakeUnique(d.Path, "b.zip"));
    }

    [Theory]
    [InlineData("10", 10)]
    [InlineData("10kb", 10240)]
    [InlineData("1.5 MB", 1572864)]
    [InlineData("2g", 2147483648)]
    public void ParseSize(string s, long v) => Assert.Equal(v, Fmt.ParseSize(s));

    [Fact]
    public void Formatting()
    {
        Assert.Equal("0 B", Fmt.Bytes(0));
        Assert.Equal("1.00 KB", Fmt.Bytes(1024));
        Assert.Equal("1.50 MB", Fmt.Bytes(1572864));
        Assert.Equal("?", Fmt.Bytes(-1));
        Assert.Equal("1m 05s", Fmt.Eta(TimeSpan.FromSeconds(65)));
        Assert.Equal("2h 00m", Fmt.Eta(TimeSpan.FromHours(2)));
        Assert.Equal("1d 3h", Fmt.Eta(TimeSpan.FromHours(27)));
        Assert.Equal("", Fmt.Eta(null));
    }
}

public class RuleTests
{
    private static LinkInfo Info(string file, long size = 1000, string host = "example.com", Availability a = Availability.Online)
        => new($"http://{host}/{file}", host, file, size, a, null);

    [Fact]
    public void Conditions()
    {
        Assert.True(new RuleCondition { Field = RuleField.Extension, Op = RuleOp.Equals, Value = "jpg" }.Matches(Info("a.JPG")));
        Assert.True(new RuleCondition { Field = RuleField.FileName, Op = RuleOp.Regex, Value = @"^S\d+E\d+" }.Matches(Info("s01e02.mkv")));
        Assert.False(new RuleCondition { Field = RuleField.FileName, Op = RuleOp.Regex, Value = "([" }.Matches(Info("a")));   // bad regex never throws
        Assert.True(new RuleCondition { Field = RuleField.Size, Op = RuleOp.LessThan, Value = "1kb" }.Matches(Info("a", 500)));
        Assert.False(new RuleCondition { Field = RuleField.Size, Op = RuleOp.LessThan, Value = "1kb" }.Matches(Info("a", 5000)));
        Assert.True(new RuleCondition { Field = RuleField.Category, Op = RuleOp.Equals, Value = "Video" }.Matches(Info("a.mp4")));
        Assert.True(new RuleCondition { Field = RuleField.Host, Op = RuleOp.EndsWith, Value = "example.com" }.Matches(Info("a")));
        Assert.True(new RuleCondition { Field = RuleField.Availability, Op = RuleOp.Equals, Value = "Offline" }.Matches(Info("a", a: Availability.Offline)));
    }

    [Fact]
    public void Rule_And_Or()
    {
        var r = new LinkFilterRule
        {
            MatchAll = true,
            Conditions =
            {
                new RuleCondition { Field = RuleField.Extension, Op = RuleOp.Equals, Value = "zip" },
                new RuleCondition { Field = RuleField.Size, Op = RuleOp.GreaterThan, Value = "1kb" }
            }
        };
        Assert.True(r.Matches(Info("a.zip", 5000)));
        Assert.False(r.Matches(Info("a.zip", 10)));
        r.MatchAll = false;
        Assert.True(r.Matches(Info("a.zip", 10)));
        r.Enabled = false;
        Assert.False(r.Matches(Info("a.zip", 5000)));
    }

    [Fact]
    public void Schedule_Window_Same_Day_And_Overnight()
    {
        var r = new ScheduleRule { Start = TimeSpan.FromHours(9), End = TimeSpan.FromHours(17), Days = 0b0111110 };   // Mon-Fri
        var mon10 = new DateTime(2025, 1, 6, 10, 0, 0);       // Monday
        var sat10 = new DateTime(2025, 1, 4, 10, 0, 0);
        Assert.True(r.IsActive(mon10));
        Assert.False(r.IsActive(sat10));
        Assert.False(r.IsActive(new DateTime(2025, 1, 6, 17, 0, 0)));      // end is exclusive
        Assert.False(r.IsActive(new DateTime(2025, 1, 6, 8, 59, 0)));

        var night = new ScheduleRule { Start = TimeSpan.FromHours(22), End = TimeSpan.FromHours(6), Days = 0b0000010 };   // Monday nights only
        Assert.True(night.IsActive(new DateTime(2025, 1, 6, 23, 0, 0)));    // Mon 23:00
        Assert.True(night.IsActive(new DateTime(2025, 1, 7, 5, 0, 0)));     // Tue 05:00 belongs to Monday's window
        Assert.False(night.IsActive(new DateTime(2025, 1, 6, 5, 0, 0)));    // Mon 05:00 belongs to Sunday's
        Assert.False(night.IsActive(new DateTime(2025, 1, 7, 23, 0, 0)));

        Assert.True(new ScheduleRule { Start = TimeSpan.Zero, End = TimeSpan.Zero }.IsActive(mon10));    // whole day
        Assert.False(new ScheduleRule { Enabled = false }.IsActive(mon10));
    }
}

public class RemoteTests
{
    [Fact]
    public void ClickNLoad_Decrypt_Roundtrip()
    {
        var key = Enumerable.Range(0, 16).Select(i => (byte)(i * 11 + 3)).ToArray();
        var plain = "http://a.com/1.zip\r\nhttp://a.com/2.zip";
        var bytes = Encoding.UTF8.GetBytes(plain);
        var padded = new byte[(bytes.Length + 15) / 16 * 16];
        Array.Copy(bytes, padded, bytes.Length);                       // zero padded like JDownloader's senders
        using var aes = Aes.Create();
        aes.Mode = CipherMode.CBC; aes.Padding = PaddingMode.None; aes.Key = key; aes.IV = key;
        var crypted = Convert.ToBase64String(aes.CreateEncryptor().TransformFinalBlock(padded, 0, padded.Length));
        var jk = $"function f(){{ return '{Convert.ToHexString(key).ToLower()}'; }}";
        Assert.Equal(plain, RemoteServices.DecryptClickNLoad(jk, crypted));
        Assert.Equal(plain, RemoteServices.DecryptClickNLoad(jk, crypted.Replace('+', ' ')));      // form-decoding turns + into space
        Assert.Null(RemoteServices.DecryptClickNLoad("garbage", crypted));
        Assert.Null(RemoteServices.DecryptClickNLoad(jk, "!!notbase64"));
    }

    private static (RemoteServices rs, AppSettings s, DownloadManager dm, LinkGrabber g, HttpClientProvider http, TempDir dir) Make(int cnlPort, int apiPort)
    {
        var dir = new TempDir();
        AppPaths.Override(dir.Path);
        var s = Env.Settings(x => { x.ClickNLoadPort = cnlPort; x.ApiPort = apiPort; x.ApiEnabled = true; x.DownloadFolder = dir.Sub("dl"); });
        var http = new HttpClientProvider(s);
        var acc = new AccountManager(Path.Combine(dir.Path, "acc.json"));
        var dm = new DownloadManager(s, http, acc, Path.Combine(dir.Path, "list.json"), new HistoryStore(Path.Combine(dir.Path, "h.json")));
        var g = new LinkGrabber(s, http, dm, acc);
        return (new RemoteServices(s, g, dm), s, dm, g, http, dir);
    }

    private static int FreePort()
    {
        var t = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0); t.Start();
        int p = ((IPEndPoint)t.LocalEndpoint).Port; t.Stop(); return p;
    }

    [Fact]
    public async Task ClickNLoad_Over_Real_Socket_Adds_Links_And_Checks_Host()
    {
        using var web = new TestServer();
        web.AddFile("/one.bin", 1234);
        int cnl = FreePort(), api = FreePort();
        var (rs, s, dm, g, http, dir) = Make(cnl, api);
        using (dir) using (http) using (rs)
        {
            rs.Apply();
            Assert.StartsWith("Listening", rs.CnlStatus);
            using var client = new HttpClient(new HttpClientHandler { UseProxy = false });

            Assert.Equal("JDownloader\r\n", await client.GetStringAsync($"http://127.0.0.1:{cnl}/flash"));
            Assert.Contains("jdownloader=true", await client.GetStringAsync($"http://127.0.0.1:{cnl}/jdcheck.js"));

            var resp = await client.PostAsync($"http://127.0.0.1:{cnl}/flash/add", new FormUrlEncodedContent(new Dictionary<string, string>
            { ["urls"] = web.Base + "/one.bin", ["package"] = "CnL pkg", ["passwords"] = "pw1" }));
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            Assert.True(await Env.WaitFor(() => g.List.ItemCount == 1));
            var item = g.List.SnapshotItems()[0];
            Assert.Equal("one.bin", item.FileName);
            Assert.Equal("CnL pkg", item.Package!.Name);
            Assert.Contains("pw1", item.Package.Passwords);

            // wrong Host header (DNS rebinding) is refused
            var bad = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{cnl}/flash");
            bad.Headers.Host = "evil.example.com";
            Assert.Equal(HttpStatusCode.Forbidden, (await client.SendAsync(bad)).StatusCode);

            // no links -> failure
            var none = await client.PostAsync($"http://127.0.0.1:{cnl}/flash/add", new FormUrlEncodedContent(new Dictionary<string, string> { ["urls"] = "nothing here" }));
            Assert.Equal(HttpStatusCode.InternalServerError, none.StatusCode);
        }
    }

    [Fact]
    public async Task Api_Requires_Token()
    {
        using var web = new TestServer();
        web.AddFile("/api.bin", 500);
        int cnl = FreePort(), api = FreePort();
        var (rs, s, dm, g, http, dir) = Make(cnl, api);
        using (dir) using (http) using (rs)
        {
            rs.Apply();
            using var client = new HttpClient(new HttpClientHandler { UseProxy = false });
            Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync($"http://127.0.0.1:{api}/api/status")).StatusCode);
            var req = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{api}/api/add")
            { Content = new StringContent("{\"urls\":[\"" + web.Base + "/api.bin\"]}", Encoding.UTF8, "application/json") };
            req.Headers.Add("X-Fetchly-Token", "wrong");
            Assert.Equal(HttpStatusCode.Unauthorized, (await client.SendAsync(req)).StatusCode);

            var ok = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{api}/api/add")
            { Content = new StringContent("{\"urls\":[\"" + web.Base + "/api.bin\"]}", Encoding.UTF8, "application/json") };
            ok.Headers.Add("X-Fetchly-Token", s.ApiToken);
            Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(ok)).StatusCode);
            Assert.True(await Env.WaitFor(() => g.List.ItemCount == 1));

            var st = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{api}/api/status");
            st.Headers.TryAddWithoutValidation("Authorization", "Bearer " + s.ApiToken);
            var body = await (await client.SendAsync(st)).Content.ReadAsStringAsync();
            Assert.Contains("\"grabber\":1", body);
        }
    }

    [Fact]
    public void CrawlJob_Json_And_Legacy()
    {
        var json = "[{\"text\":\"http://a/1.zip\\nhttp://a/2.zip\",\"packageName\":\"P\",\"autoStart\":\"TRUE\",\"priority\":\"HIGH\",\"downloadFolder\":\"C:\\\\x\",\"extractPasswords\":[\"a\",\"b\"]}]";
        var r = LinkImport.ParseCrawlJob(json);
        Assert.Single(r);
        Assert.Equal("P", r[0].PackageName); Assert.True(r[0].AutoStart); Assert.Equal(LinkPriority.High, r[0].Priority);
        Assert.Equal("C:\\x", r[0].Folder); Assert.Contains("a", r[0].Password); Assert.Equal(2, LinkParser.ExtractUrls(r[0].Text).Count);

        var legacy = "text=http://a/1.zip\npackageName=Legacy\nautoStart=FALSE\n->NEW ENTRY<-\ntext=http://b/2.zip\npackageName=Second\n";
        var l = LinkImport.ParseCrawlJob(legacy);
        Assert.Equal(2, l.Count);
        Assert.Equal("Legacy", l[0].PackageName); Assert.False(l[0].AutoStart);
        Assert.Equal("Second", l[1].PackageName);

        var plain = LinkImport.ParseCrawlJob("http://x/1.bin");
        Assert.Single(plain); Assert.Contains("x/1.bin", plain[0].Text);
    }
}

public class StorageTests
{
    [Fact]
    public void Settings_Roundtrip_Including_Rules_And_Secrets()
    {
        using var d = new TempDir();
        var path = Path.Combine(d.Path, "s.json");
        using (var st = new SettingsStore(path))
        {
            st.Settings.MaxConcurrentDownloads = 7;
            st.Settings.ProxyPassword = "hunter2";
            st.Settings.LinkFilters.Add(new LinkFilterRule { Name = "no jpg", Conditions = { new RuleCondition { Field = RuleField.Extension, Op = RuleOp.Equals, Value = "jpg" } } });
            st.Settings.Packagizer.Add(new PackagizerRule { SetPackageName = "X", SetPriority = LinkPriority.High });
            st.Settings.Schedules.Add(new ScheduleRule { Name = "night", Start = TimeSpan.FromHours(23), End = TimeSpan.FromHours(5) });
            st.SaveNow();
        }
        Assert.True(File.Exists(path), string.Join("\n", Log.Snapshot().Select(e => e.ToString())));
        var text = File.ReadAllText(path);
        Assert.DoesNotContain("hunter2", text);
        using var st2 = new SettingsStore(path);
        Assert.Equal(7, st2.Settings.MaxConcurrentDownloads);
        Assert.Equal("hunter2", st2.Settings.ProxyPassword);
        Assert.Single(st2.Settings.LinkFilters);
        Assert.Equal(RuleField.Extension, st2.Settings.LinkFilters[0].Conditions[0].Field);
        Assert.Equal(LinkPriority.High, st2.Settings.Packagizer[0].SetPriority);
        Assert.Equal(TimeSpan.FromHours(23), st2.Settings.Schedules[0].Start);
    }

    [Fact]
    public void Accounts_Encrypted_And_Matched()
    {
        using var d = new TempDir();
        var path = Path.Combine(d.Path, "a.json");
        var m = new AccountManager(path);
        m.Accounts.Add(new Account { HostPattern = "example.com", Username = "u", Password = "secret!" });
        m.Accounts.Add(new Account { HostPattern = "*.other.org", Username = "o", Password = "x", Enabled = false });
        m.Save();
        Assert.DoesNotContain("secret!", File.ReadAllText(path));
        var m2 = new AccountManager(path);
        Assert.Equal("secret!", m2.Find("sub.example.com")!.Password);
        Assert.NotNull(m2.Find("example.com"));
        Assert.Null(m2.Find("notexample.com"));
        Assert.Null(m2.Find("a.other.org"));          // disabled
    }

    [Fact]
    public void PackageList_Persistence_Roundtrip_And_Transient_State_Reset()
    {
        var list = new PackageList();
        var p = new DownloadPackage { Name = "P", Folder = @"C:\x", ExtractAfter = true, Passwords = { "pw" } };
        var a = new DownloadItem { Url = "http://h/a.bin", FileName = "a.bin", TotalSize = 100, Downloaded = 40, State = DownloadState.Downloading, Priority = LinkPriority.High };
        a.SetAuth("u", "p");
        var b = new DownloadItem { Url = "http://h/b.bin", State = DownloadState.Finished };
        list.AddItems(p, new[] { a, b });
        var json = list.Serialize();
        Assert.DoesNotContain("\"p\"", json.Replace("\"Passwords\"", ""));      // password only stored encrypted
        var list2 = new PackageList();
        list2.Load(json, true);
        var items = list2.SnapshotItems();
        Assert.Equal(2, items.Length);
        Assert.Equal(DownloadState.Queued, items[0].State);          // was Downloading
        Assert.Equal(DownloadState.Finished, items[1].State);
        Assert.Equal(LinkPriority.High, items[0].Priority);
        Assert.Equal("p", items[0].GetAuthPassword());
        Assert.Same(items[0].Package, list2.Packages[0]);
        Assert.Equal(2, list2.FlatItems.Count);
    }

    [Fact]
    public void PackageList_Move_And_Remove()
    {
        var list = new PackageList();
        var p1 = new DownloadPackage { Name = "1" }; var p2 = new DownloadPackage { Name = "2" };
        var i = Enumerable.Range(0, 4).Select(n => new DownloadItem { Url = $"http://h/{n}" }).ToArray();
        list.AddItems(p1, i.Take(3)); list.AddItems(p2, i.Skip(3));
        list.MoveItems(new[] { i[2] }, MoveDirection.Top);
        Assert.Equal(new[] { i[2], i[0], i[1] }, p1.Items);
        list.MoveItems(new[] { i[2] }, MoveDirection.Down);
        Assert.Equal(new[] { i[0], i[2], i[1] }, p1.Items);
        list.MovePackages(new[] { p2 }, MoveDirection.Top);
        Assert.Equal(new[] { p2, p1 }, list.Packages);
        Assert.Equal(i[3], list.FlatItems[0]);
        list.RemoveItems(new[] { i[3] });
        Assert.Single(list.Packages);                           // empty package disappears
        list.MoveItemsToPackage(new[] { i[0] }, new DownloadPackage { Name = "new" });
        Assert.Equal(2, list.Packages.Count);
    }

    [Fact]
    public void Package_Aggregates()
    {
        var p = new DownloadPackage();
        p.Items.Add(new DownloadItem { TotalSize = 100, Downloaded = 100, State = DownloadState.Finished });
        p.Items.Add(new DownloadItem { TotalSize = 300, Downloaded = 100, State = DownloadState.Downloading, Speed = 50 });
        p.Refresh();
        Assert.Equal(2, p.Count); Assert.Equal(1, p.FinishedCount);
        Assert.Equal(400, p.TotalSize); Assert.Equal(200, p.Downloaded);
        Assert.Equal(0.5, p.Progress, 3);
        Assert.Equal(TimeSpan.FromSeconds(4), p.Eta);
    }

    [Fact]
    public async Task Hash_Verifier()
    {
        using var d = new TempDir();
        var f = Path.Combine(d.Path, "x.bin");
        File.WriteAllBytes(f, Encoding.ASCII.GetBytes("hello world"));
        Assert.Equal("5eb63bbbe01eeed093cb22bb8f5acdc3", await HashVerifier.ComputeAsync(f, "md5", CancellationToken.None));
        Assert.Equal("2aae6c35c94fcfb415dbe95f408b9ce91ee846ed", await HashVerifier.ComputeAsync(f, "sha1", CancellationToken.None));
        Assert.Equal("0d4a1185", await HashVerifier.ComputeAsync(f, "crc32", CancellationToken.None));
        Assert.True((await HashVerifier.VerifyAsync(f, "md5:5EB63BBBE01EEED093CB22BB8F5ACDC3", CancellationToken.None)).ok);
        Assert.False((await HashVerifier.VerifyAsync(f, "sha256:" + new string('0', 64), CancellationToken.None)).ok);
        Assert.True(HashVerifier.TryParse("0d4a1185", out var a, out _)); Assert.Equal("crc32", a);
        Assert.False(HashVerifier.TryParse("md5:xyz", out _, out _));
    }
}

public class ExtractionTests
{
    private static string MakeZip(string dir, string name, params (string entry, string content)[] entries)
    {
        var path = Path.Combine(dir, name);
        using var fs = File.Create(path);
        using var zip = new ZipArchive(fs, ZipArchiveMode.Create);
        foreach (var (entry, content) in entries)
        {
            var e = zip.CreateEntry(entry);
            using var w = new StreamWriter(e.Open());
            w.Write(content);
        }
        return path;
    }

    [Fact]
    public void Zip_Extracts_With_Nested_Folders()
    {
        using var d = new TempDir();
        var z = MakeZip(d.Path, "a.zip", ("one.txt", "1"), ("sub/two.txt", "22"));
        var res = Extractor.Extract(z, Path.Combine(d.Path, "out"), Array.Empty<string>(), CancellationToken.None);
        Assert.True(res.Success, res.Error);
        Assert.Equal("1", File.ReadAllText(Path.Combine(d.Path, "out", "one.txt")));
        Assert.Equal("22", File.ReadAllText(Path.Combine(d.Path, "out", "sub", "two.txt")));
    }

    [Fact]
    public void ZipSlip_Entries_Are_Skipped()
    {
        using var d = new TempDir();
        var z = MakeZip(d.Path, "evil.zip", ("ok.txt", "fine"), ("../escaped.txt", "bad"), ("..\\escaped2.txt", "bad"));
        var res = Extractor.Extract(z, Path.Combine(d.Path, "out"), Array.Empty<string>(), CancellationToken.None);
        Assert.True(res.Success, res.Error);
        Assert.True(File.Exists(Path.Combine(d.Path, "out", "ok.txt")));
        Assert.False(File.Exists(Path.Combine(d.Path, "escaped.txt")));
        Assert.False(File.Exists(Path.Combine(d.Path, "escaped2.txt")));
    }

    [Fact]
    public void Corrupt_Archive_Reports_Failure_Not_Exception()
    {
        using var d = new TempDir();
        var p = Path.Combine(d.Path, "broken.zip");
        File.WriteAllBytes(p, new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 });
        var res = Extractor.Extract(p, Path.Combine(d.Path, "out"), Array.Empty<string>(), CancellationToken.None);
        Assert.False(res.Success);
        Assert.False(string.IsNullOrEmpty(res.Error));
    }

    [Fact]
    public void Split_Numbered_Volumes_Are_Joined()
    {
        using var d = new TempDir();
        var z = MakeZip(d.Path, "whole.zip", ("a.txt", new string('a', 5000)), ("b.txt", new string('b', 5000)));
        var bytes = File.ReadAllBytes(z);
        File.Delete(z);
        int half = bytes.Length / 2;
        File.WriteAllBytes(Path.Combine(d.Path, "split.zip.001"), bytes[..half]);
        File.WriteAllBytes(Path.Combine(d.Path, "split.zip.002"), bytes[half..]);
        var res = Extractor.Extract(Path.Combine(d.Path, "split.zip.001"), Path.Combine(d.Path, "out"), Array.Empty<string>(), CancellationToken.None);
        Assert.True(res.Success, res.Error);
        Assert.Equal(5000, File.ReadAllText(Path.Combine(d.Path, "out", "a.txt")).Length);
        Assert.Equal(2, res.Volumes.Count);
    }
}
