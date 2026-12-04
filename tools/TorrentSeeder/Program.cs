// Local test seeder: creates a payload + .torrent and seeds it on 127.0.0.1 so Fetchly's torrent support can be tried offline.
//   dotnet run --project tools/TorrentSeeder -- [outputFolder] [sizeMB] [port]
// Then in Fetchly: Settings > Torrents > Extra peers: 127.0.0.1:<port>, add the printed .torrent file.
using System.Net;
using MonoTorrent;
using MonoTorrent.Client;

string root = Path.GetFullPath(args.Length > 0 ? args[0] : Path.Combine(Path.GetTempPath(), "fetchly-seeder"));
int sizeMb = args.Length > 1 ? int.Parse(args[1]) : 200;
int port = args.Length > 2 ? int.Parse(args[2]) : 6999;
Directory.CreateDirectory(root);
string data = Path.Combine(root, "data");
string payload = Path.Combine(data, "demo-video.bin");
Directory.CreateDirectory(data);
if (!File.Exists(payload) || new FileInfo(payload).Length != sizeMb * 1024L * 1024)
{
    Console.WriteLine($"Creating {sizeMb} MB payload...");
    var rnd = new Random(12345);
    var buf = new byte[1024 * 1024];
    using var fs = File.Create(payload);
    for (int i = 0; i < sizeMb; i++) { rnd.NextBytes(buf); fs.Write(buf); }
}
var dict = await new TorrentCreator().CreateAsync(new TorrentFileSource(payload));
string torrentPath = Path.Combine(root, "demo-video.torrent");
File.WriteAllBytes(torrentPath, dict.Encode());
var torrent = Torrent.Load(torrentPath);

var engine = new ClientEngine(new EngineSettingsBuilder
{
    CacheDirectory = Path.Combine(root, "cache"),
    DhtEndPoint = null, AllowLocalPeerDiscovery = false, AllowPortForwarding = false,
    ListenEndPoints = new Dictionary<string, IPEndPoint> { ["ipv4"] = new IPEndPoint(IPAddress.Loopback, port) }
}.ToSettings());
var mgr = await engine.AddAsync(torrent, data, new TorrentSettingsBuilder { AllowDht = false, AllowPeerExchange = false }.ToSettings());
await mgr.StartAsync();
Console.WriteLine($"Seeding {torrent.Name} ({torrent.Size / 1024 / 1024} MB) on 127.0.0.1:{port}");
Console.WriteLine($"Torrent file: {torrentPath}");
Console.WriteLine($"Magnet: magnet:?xt=urn:btih:{torrent.InfoHashes.V1OrV2.ToHex()}&dn={Uri.EscapeDataString(torrent.Name)}");
while (true)
{
    await Task.Delay(2000);
    Console.WriteLine($"{mgr.State}  peers={mgr.OpenConnections}  up={mgr.Monitor.UploadRate / 1024} KB/s");
}
