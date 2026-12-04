using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Fetchly.Core;
using Xunit;

namespace Fetchly.Tests;

/// <summary>Minimal passive-mode FTP server that serves FileSpec.At-generated data.</summary>
public sealed class FakeFtpServer : IDisposable
{
    private readonly TcpListener _l;
    private readonly CancellationTokenSource _cts = new();
    public int Port { get; }
    public Dictionary<string, long> Files { get; } = new();
    public List<string> Commands { get; } = new();
    public string? User, Pass;
    public int ThrottleBps;

    public FakeFtpServer()
    {
        _l = new TcpListener(IPAddress.Loopback, 0); _l.Start();
        Port = ((IPEndPoint)_l.LocalEndpoint).Port;
        _ = Task.Run(async () =>
        {
            while (!_cts.IsCancellationRequested)
            {
                TcpClient c;
                try { c = await _l.AcceptTcpClientAsync(_cts.Token); } catch { return; }
                _ = Task.Run(() => Session(c));
            }
        });
    }

    private async Task Session(TcpClient c)
    {
        using var _ = c;
        var s = c.GetStream();
        var rd = new StreamReader(s, Encoding.ASCII);
        async Task Send(string line) { var b = Encoding.ASCII.GetBytes(line + "\r\n"); await s.WriteAsync(b); await s.FlushAsync(); }
        TcpListener? data = null;
        long rest = 0;
        try
        {
            await Send("220 fake ftp");
            string? line;
            while ((line = await rd.ReadLineAsync()) != null)
            {
                lock (Commands) Commands.Add(line);
                var sp = line.IndexOf(' ');
                var cmd = (sp < 0 ? line : line[..sp]).ToUpperInvariant();
                var arg = sp < 0 ? "" : line[(sp + 1)..];
                switch (cmd)
                {
                    case "USER": User = arg; await Send("331 need password"); break;
                    case "PASS": Pass = arg; await Send("230 ok"); break;
                    case "PWD": case "XPWD": await Send("257 \"/\" is current"); break;
                    case "TYPE": await Send("200 type set"); break;
                    case "CWD": await Send("250 ok"); break;
                    case "FEAT": await Send("211 no features"); break;
                    case "OPTS": await Send("200 ok"); break;
                    case "SYST": await Send("215 UNIX"); break;
                    case "SIZE":
                        if (Files.TryGetValue(arg.TrimStart('/'), out var len)) await Send($"213 {len}");
                        else await Send("550 not found");
                        break;
                    case "PASV":
                        data?.Stop();
                        data = new TcpListener(IPAddress.Loopback, 0); data.Start();
                        int p = ((IPEndPoint)data.LocalEndpoint).Port;
                        await Send($"227 Entering Passive Mode (127,0,0,1,{p / 256},{p % 256})");
                        break;
                    case "EPSV":
                        data?.Stop();
                        data = new TcpListener(IPAddress.Loopback, 0); data.Start();
                        await Send($"229 Entering Extended Passive Mode (|||{((IPEndPoint)data.LocalEndpoint).Port}|)");
                        break;
                    case "REST": rest = long.Parse(arg); await Send("350 restarting"); break;
                    case "RETR":
                        {
                            if (!Files.TryGetValue(arg.TrimStart('/'), out var flen) || data == null) { await Send("550 not found"); break; }
                            await Send("150 opening data connection");
                            using var dc = await data.AcceptTcpClientAsync();
                            var ds = dc.GetStream();
                            var buf = new byte[8192];
                            long pos = rest;
                            var sw = System.Diagnostics.Stopwatch.StartNew();
                            long sent = 0;
                            while (pos < flen)
                            {
                                int n = (int)Math.Min(buf.Length, flen - pos);
                                for (int i = 0; i < n; i++) buf[i] = FileSpec.At(pos + i);
                                await ds.WriteAsync(buf.AsMemory(0, n));
                                pos += n; sent += n;
                                if (ThrottleBps > 0)
                                {
                                    var due = TimeSpan.FromSeconds((double)sent / ThrottleBps) - sw.Elapsed;
                                    if (due > TimeSpan.Zero) await Task.Delay(due);
                                }
                            }
                            dc.Close();
                            rest = 0;
                            await Send("226 transfer complete");
                            break;
                        }
                    case "QUIT": await Send("221 bye"); return;
                    default: await Send("502 not implemented"); break;
                }
            }
        }
        catch { }
        finally { data?.Stop(); }
    }

    public void Dispose() { _cts.Cancel(); _l.Stop(); }
}

public class ProtocolTests
{
    // ---------------------------------------------------------------- FTP

    [Fact]
    public async Task Ftp_Download_With_Credentials()
    {
        using var ftp = new FakeFtpServer(); using var dir = new TempDir();
        ftp.Files["pub/data.bin"] = 700_000;
        using var http = new HttpClientProvider(Env.Settings());
        var item = new DownloadItem { Url = $"ftp://bob:s3cret@127.0.0.1:{ftp.Port}/pub/data.bin", Kind = DownloadKind.Ftp };
        var res = await new FtpDownloadJob(Env.Ctx(item, dir.Path, http)).RunAsync(CancellationToken.None);
        Assert.Equal(JobOutcome.Completed, res.Outcome);
        Assert.True(FileSpec.VerifyFile(Path.Combine(dir.Path, "data.bin"), 700_000));
        Assert.Equal("bob", ftp.User);
        Assert.Equal("s3cret", ftp.Pass);
    }

    [Fact]
    public async Task Ftp_Missing_File_Is_Offline()
    {
        using var ftp = new FakeFtpServer(); using var dir = new TempDir();
        using var http = new HttpClientProvider(Env.Settings());
        var item = new DownloadItem { Url = $"ftp://127.0.0.1:{ftp.Port}/nothing.bin", Kind = DownloadKind.Ftp };
        var res = await new FtpDownloadJob(Env.Ctx(item, dir.Path, http)).RunAsync(CancellationToken.None);
        Assert.Equal(JobOutcome.Offline, res.Outcome);
    }

    [Fact]
    public async Task Ftp_Resume_Uses_REST()
    {
        using var ftp = new FakeFtpServer(); using var dir = new TempDir();
        ftp.Files["big.bin"] = 3_000_000;
        ftp.ThrottleBps = 1_000_000;
        using var http = new HttpClientProvider(Env.Settings());
        var item = new DownloadItem { Url = $"ftp://127.0.0.1:{ftp.Port}/big.bin", Kind = DownloadKind.Ftp };
        var job = new FtpDownloadJob(Env.Ctx(item, dir.Path, http));
        using var cts = new CancellationTokenSource();
        var t = job.RunAsync(cts.Token);
        Assert.True(await Env.WaitFor(() => job.BytesDone > 500_000));
        cts.Cancel();
        Assert.Equal(JobOutcome.Stopped, (await t).Outcome);
        Assert.True(File.Exists(item.TargetPath + ".part"));

        ftp.ThrottleBps = 0;
        var res = await new FtpDownloadJob(Env.Ctx(item, dir.Path, http)).RunAsync(CancellationToken.None);
        Assert.Equal(JobOutcome.Completed, res.Outcome);
        Assert.True(FileSpec.VerifyFile(Path.Combine(dir.Path, "big.bin"), 3_000_000));
        lock (ftp.Commands) Assert.Contains(ftp.Commands, c => c.StartsWith("REST ") && c != "REST 0");
    }

    // ---------------------------------------------------------------- HLS

    private static byte[] SegData(int i) => Enumerable.Range(0, 40_000 + i * 100).Select(k => (byte)((k * 7 + i * 13) & 0xFF)).ToArray();

    private static byte[] Encrypt(byte[] plain, byte[] key, byte[] iv)
    {
        using var aes = Aes.Create();
        aes.Mode = CipherMode.CBC; aes.Padding = PaddingMode.PKCS7; aes.Key = key; aes.IV = iv;
        return aes.CreateEncryptor().TransformFinalBlock(plain, 0, plain.Length);
    }

    [Fact]
    public async Task Hls_Master_Picks_Best_Variant_And_Concatenates()
    {
        using var srv = new TestServer(); using var dir = new TempDir();
        const int n = 6;
        srv.AddText("/hls/master.m3u8",
            "#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=500000,RESOLUTION=640x360\nlow/index.m3u8\n#EXT-X-STREAM-INF:BANDWIDTH=3000000,RESOLUTION=1920x1080\nhigh/index.m3u8\n",
            "application/vnd.apple.mpegurl");
        srv.AddText("/hls/low/index.m3u8", "#EXTM3U\n#EXT-X-TARGETDURATION:4\n#EXTINF:4,\nlow.ts\n#EXT-X-ENDLIST\n", "application/vnd.apple.mpegurl");
        srv.Add("/hls/low/low.ts", new FileSpec { Content = new byte[] { 1, 2, 3 }, Length = 3 });
        var sb = new StringBuilder("#EXTM3U\n#EXT-X-TARGETDURATION:4\n#EXT-X-MEDIA-SEQUENCE:0\n");
        for (int i = 0; i < n; i++) { sb.Append($"#EXTINF:4.0,\nseg{i}.ts\n"); srv.Add($"/hls/high/seg{i}.ts", new FileSpec { Content = SegData(i), Length = SegData(i).Length }); }
        sb.Append("#EXT-X-ENDLIST\n");
        srv.AddText("/hls/high/index.m3u8", sb.ToString(), "application/vnd.apple.mpegurl");

        using var http = new HttpClientProvider(Env.Settings());
        var item = new DownloadItem { Url = srv.Base + "/hls/master.m3u8", Kind = DownloadKind.Hls };
        var res = await new HlsDownloadJob(Env.Ctx(item, dir.Path, http, b => b.MaxConnections = 3)).RunAsync(CancellationToken.None);
        Assert.Equal(JobOutcome.Completed, res.Outcome);
        Assert.Equal("master.ts", item.FileName);
        var expected = Enumerable.Range(0, n).SelectMany(SegData).ToArray();
        Assert.Equal(expected, File.ReadAllBytes(Path.Combine(dir.Path, "master.ts")));
    }

    [Fact]
    public async Task Hls_Aes128_Is_Decrypted_With_Explicit_And_Sequence_Iv()
    {
        using var srv = new TestServer(); using var dir = new TempDir();
        var key = Enumerable.Range(1, 16).Select(i => (byte)(i * 3)).ToArray();
        srv.Add("/enc/key.bin", new FileSpec { Content = key, Length = 16 });
        var iv0 = Enumerable.Range(0, 16).Select(i => (byte)(255 - i)).ToArray();
        var sb = new StringBuilder("#EXTM3U\n#EXT-X-TARGETDURATION:4\n#EXT-X-MEDIA-SEQUENCE:5\n");
        sb.Append($"#EXT-X-KEY:METHOD=AES-128,URI=\"key.bin\",IV=0x{Convert.ToHexString(iv0)}\n#EXTINF:4,\ns0.ts\n");
        sb.Append("#EXT-X-KEY:METHOD=AES-128,URI=\"key.bin\"\n#EXTINF:4,\ns1.ts\n#EXT-X-ENDLIST\n");
        var p0 = SegData(0); var p1 = SegData(1);
        srv.Add("/enc/s0.ts", new FileSpec { Content = Encrypt(p0, key, iv0), Length = Encrypt(p0, key, iv0).Length });
        var c1 = Encrypt(p1, key, HlsDownloadJob.SequenceIv(6));            // second segment has media sequence 6
        srv.Add("/enc/s1.ts", new FileSpec { Content = c1, Length = c1.Length });
        srv.AddText("/enc/index.m3u8", sb.ToString(), "application/x-mpegURL");

        using var http = new HttpClientProvider(Env.Settings());
        var item = new DownloadItem { Url = srv.Base + "/enc/index.m3u8", Kind = DownloadKind.Hls };
        var res = await new HlsDownloadJob(Env.Ctx(item, dir.Path, http)).RunAsync(CancellationToken.None);
        Assert.Equal(JobOutcome.Completed, res.Outcome);
        Assert.Equal(p0.Concat(p1).ToArray(), File.ReadAllBytes(Path.Combine(dir.Path, "index.ts")));
    }

    [Fact]
    public async Task Hls_Live_Stream_Is_Rejected()
    {
        using var srv = new TestServer(); using var dir = new TempDir();
        srv.AddText("/live.m3u8", "#EXTM3U\n#EXT-X-TARGETDURATION:4\n#EXTINF:4,\nseg.ts\n", "application/vnd.apple.mpegurl");
        using var http = new HttpClientProvider(Env.Settings());
        var item = new DownloadItem { Url = srv.Base + "/live.m3u8", Kind = DownloadKind.Hls };
        var res = await new HlsDownloadJob(Env.Ctx(item, dir.Path, http)).RunAsync(CancellationToken.None);
        Assert.Equal(JobOutcome.Failed, res.Outcome);
        Assert.Contains("Live", res.Error);
    }

    [Fact]
    public async Task Hls_Stop_And_Resume()
    {
        using var srv = new TestServer(); using var dir = new TempDir();
        const int n = 12;
        var sb = new StringBuilder("#EXTM3U\n#EXT-X-TARGETDURATION:4\n");
        var specs = new List<FileSpec>();
        for (int i = 0; i < n; i++)
        {
            sb.Append($"#EXTINF:4,\ns{i}.ts\n");
            specs.Add(srv.Add($"/r/s{i}.ts", new FileSpec { Content = SegData(i), Length = SegData(i).Length, BytesPerSecond = (_, _) => 60_000 }));
        }
        sb.Append("#EXT-X-ENDLIST\n");
        srv.AddText("/r/index.m3u8", sb.ToString(), "application/vnd.apple.mpegurl");
        using var http = new HttpClientProvider(Env.Settings());
        var item = new DownloadItem { Url = srv.Base + "/r/index.m3u8", Kind = DownloadKind.Hls };
        var job = new HlsDownloadJob(Env.Ctx(item, dir.Path, http, b => b.MaxConnections = 2));
        using var cts = new CancellationTokenSource();
        var t = job.RunAsync(cts.Token);
        Assert.True(await Env.WaitFor(() => job.BytesDone > 100_000));
        cts.Cancel();
        Assert.Equal(JobOutcome.Stopped, (await t).Outcome);

        foreach (var s in specs) s.BytesPerSecond = null;
        var res = await new HlsDownloadJob(Env.Ctx(item, dir.Path, http, b => b.MaxConnections = 2)).RunAsync(CancellationToken.None);
        Assert.Equal(JobOutcome.Completed, res.Outcome);
        var expected = Enumerable.Range(0, n).SelectMany(SegData).ToArray();
        Assert.Equal(expected, File.ReadAllBytes(item.TargetPath!));
    }

    [Fact]
    public void Hls_Parser_Handles_ByteRange_And_Map()
    {
        var text = "#EXTM3U\n#EXT-X-MAP:URI=\"init.mp4\",BYTERANGE=\"720@0\"\n#EXTINF:4,\n#EXT-X-BYTERANGE:1000@720\nmedia.mp4\n#EXTINF:4,\n#EXT-X-BYTERANGE:500\nmedia.mp4\n#EXT-X-ENDLIST\n";
        var m = HlsParser.ParseMedia(text, new Uri("http://h/p/x.m3u8"));
        Assert.True(m.Ended);
        Assert.Equal(720, m.Map!.RangeLength);
        Assert.Equal(2, m.Segments.Count);
        Assert.Equal(720, m.Segments[0].RangeOffset); Assert.Equal(1000, m.Segments[0].RangeLength);
        Assert.Equal(1720, m.Segments[1].RangeOffset); Assert.Equal(500, m.Segments[1].RangeLength);
        Assert.Equal("http://h/p/media.mp4", m.Segments[0].Uri.AbsoluteUri);
    }
}
