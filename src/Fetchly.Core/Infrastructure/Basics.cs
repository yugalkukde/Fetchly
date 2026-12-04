using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text;

namespace Fetchly.Core;

/// <summary>Base class for anything bound to the UI.</summary>
public abstract class ObservableObject : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    protected bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        Raise(name);
        return true;
    }

    protected void Raise([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    protected void RaiseMany(params string[] names)
    {
        foreach (var n in names) Raise(n);
    }
}

/// <summary>
/// Bridge to the UI thread. The WPF app wires these delegates up; in tests everything runs inline.
/// </summary>
public static class UiContext
{
    public static Func<bool>? CheckAccess { get; set; }
    public static Action<Action>? Send { get; set; }
    public static Action<Action>? Post { get; set; }

    public static void Invoke(Action a)
    {
        var send = Send;
        if (send == null || (CheckAccess?.Invoke() ?? true)) a();
        else send(a);
    }

    public static void BeginInvoke(Action a)
    {
        var post = Post;
        if (post == null) a();
        else post(a);
    }
}

/// <summary>ObservableCollection with cheap bulk replace (single Reset notification).</summary>
public sealed class BulkObservableCollection<T> : ObservableCollection<T>
{
    public void ReplaceAll(IEnumerable<T> items)
    {
        CheckReentrancy();
        Items.Clear();
        foreach (var i in items) Items.Add(i);
        OnPropertyChanged(new PropertyChangedEventArgs("Count"));
        OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }
}

/// <summary>Where Fetchly keeps its files. Can be redirected (tests, portable mode).</summary>
public static class AppPaths
{
    private static string? _dataDir;

    public static string DataDir
    {
        get
        {
            if (_dataDir == null)
            {
                _dataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Fetchly");
            }
            Directory.CreateDirectory(_dataDir);
            return _dataDir;
        }
    }

    public static void Override(string dir) { _dataDir = dir; }

    public static string File(string name) => Path.Combine(DataDir, name);
    public static string LogDir => Directory.CreateDirectory(Path.Combine(DataDir, "logs")).FullName;

    /// <summary>The user's real Downloads folder (not just %USERPROFILE%\Downloads).</summary>
    public static string DefaultDownloadFolder()
    {
        try
        {
            // FOLDERID_Downloads
            var guid = new Guid("374DE290-123F-4565-9164-39C4925E467B");
            if (SHGetKnownFolderPath(ref guid, 0, IntPtr.Zero, out var p) == 0 && p != IntPtr.Zero)
            {
                var s = System.Runtime.InteropServices.Marshal.PtrToStringUni(p);
                System.Runtime.InteropServices.Marshal.FreeCoTaskMem(p);
                if (!string.IsNullOrWhiteSpace(s)) return s;
            }
        }
        catch { /* fall through */ }
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
    }

    [System.Runtime.InteropServices.DllImport("shell32.dll")]
    private static extern int SHGetKnownFolderPath(ref Guid rfid, uint dwFlags, IntPtr hToken, out IntPtr ppszPath);
}

/// <summary>Crash-safe small-file writes.</summary>
public static class AtomicFile
{
    public static void WriteAllText(string path, string text)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, text, new UTF8Encoding(false));
        if (File.Exists(path))
        {
            try { File.Replace(tmp, path, path + ".bak", true); return; }
            catch (IOException) { /* fall back below */ }
        }
        File.Move(tmp, path, true);
    }

    public static string? ReadAllTextWithBackup(string path)
    {
        foreach (var p in new[] { path, path + ".bak" })
        {
            try { if (File.Exists(p)) return File.ReadAllText(p); }
            catch { /* try next */ }
        }
        return null;
    }
}

public enum LogLevel { Debug, Info, Warn, Error }

public sealed record LogEntry(DateTime Time, LogLevel Level, string Message)
{
    public override string ToString() => $"{Time:HH:mm:ss.fff} [{Level}] {Message}";
}

/// <summary>Tiny in-memory + optional file logger.</summary>
public static class Log
{
    private static readonly object Gate = new();
    private static readonly Queue<LogEntry> Ring = new();
    private const int MaxEntries = 3000;
    private static StreamWriter? _file;
    private static string? _fileDay;

    public static bool FileEnabled { get; set; }
    public static event Action<LogEntry>? EntryAdded;

    public static IReadOnlyList<LogEntry> Snapshot()
    {
        lock (Gate) return Ring.ToArray();
    }

    public static void Clear() { lock (Gate) Ring.Clear(); }

    public static void Debug(string m) => Write(LogLevel.Debug, m);
    public static void Info(string m) => Write(LogLevel.Info, m);
    public static void Warn(string m) => Write(LogLevel.Warn, m);
    public static void Error(string m, Exception? ex = null) => Write(LogLevel.Error, ex == null ? m : $"{m}: {ex.GetType().Name}: {ex.Message}");

    private static void Write(LogLevel level, string message)
    {
        var e = new LogEntry(DateTime.Now, level, message);
        lock (Gate)
        {
            Ring.Enqueue(e);
            while (Ring.Count > MaxEntries) Ring.Dequeue();
            if (FileEnabled)
            {
                try
                {
                    var day = e.Time.ToString("yyyyMMdd");
                    if (_file == null || _fileDay != day)
                    {
                        _file?.Dispose();
                        _file = new StreamWriter(Path.Combine(AppPaths.LogDir, $"fetchly-{day}.log"), true, new UTF8Encoding(false)) { AutoFlush = true };
                        _fileDay = day;
                    }
                    _file.WriteLine(e.ToString());
                }
                catch { /* logging must never throw */ }
            }
        }
        try { EntryAdded?.Invoke(e); } catch { }
    }
}

/// <summary>DPAPI helper for secrets stored on disk (current-user scope).</summary>
public static class Secret
{
    public static string Protect(string? plain)
    {
        if (string.IsNullOrEmpty(plain)) return "";
        var data = Encoding.UTF8.GetBytes(plain);
        try
        {
            var enc = System.Security.Cryptography.ProtectedData.Protect(data, Entropy, System.Security.Cryptography.DataProtectionScope.CurrentUser);
            return "dpapi:" + Convert.ToBase64String(enc);
        }
        catch (PlatformNotSupportedException)
        {
            return "plain:" + Convert.ToBase64String(data);
        }
    }

    public static string Unprotect(string? stored)
    {
        if (string.IsNullOrEmpty(stored)) return "";
        try
        {
            if (stored.StartsWith("dpapi:"))
            {
                var dec = System.Security.Cryptography.ProtectedData.Unprotect(Convert.FromBase64String(stored[6..]), Entropy, System.Security.Cryptography.DataProtectionScope.CurrentUser);
                return Encoding.UTF8.GetString(dec);
            }
            if (stored.StartsWith("plain:")) return Encoding.UTF8.GetString(Convert.FromBase64String(stored[6..]));
        }
        catch { /* corrupt or from another user */ }
        return "";
    }

    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("Fetchly.v1");
}

public static class Fmt
{
    private static readonly string[] Units = { "B", "KB", "MB", "GB", "TB", "PB" };

    public static string Bytes(long n)
    {
        if (n < 0) return "?";
        if (n < 1024) return $"{n} B";
        double v = n;
        int i = 0;
        while (v >= 1024 && i < Units.Length - 1) { v /= 1024; i++; }
        var s = v >= 100 ? v.ToString("0") : v >= 10 ? v.ToString("0.0") : v.ToString("0.00");
        return $"{s} {Units[i]}";
    }

    public static string Speed(long bytesPerSecond) => bytesPerSecond <= 0 ? "" : Bytes(bytesPerSecond) + "/s";

    public static string Eta(TimeSpan? t)
    {
        if (t == null || t.Value < TimeSpan.Zero) return "";
        var s = t.Value;
        if (s.TotalDays >= 1) return $"{(int)s.TotalDays}d {s.Hours}h";
        if (s.TotalHours >= 1) return $"{(int)s.TotalHours}h {s.Minutes:00}m";
        if (s.TotalMinutes >= 1) return $"{s.Minutes}m {s.Seconds:00}s";
        return $"{Math.Max(1, s.Seconds)}s";
    }

    /// <summary>Parses "10", "10kb", "1.5 MB", "2g" into bytes. Returns null if not parseable.</summary>
    public static long? ParseSize(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var m = System.Text.RegularExpressions.Regex.Match(text.Trim(), @"^(\d+(?:[.,]\d+)?)\s*([kmgtp]?)i?b?$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (!m.Success) return null;
        if (!double.TryParse(m.Groups[1].Value.Replace(',', '.'), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var v)) return null;
        var unit = m.Groups[2].Value.ToLowerInvariant();
        int pow = unit switch { "k" => 1, "m" => 2, "g" => 3, "t" => 4, "p" => 5, _ => 0 };
        return (long)(v * Math.Pow(1024, pow));
    }
}

public enum FileCategory { Other, Video, Audio, Image, Archive, Document, Executable, Torrent }

public static class FileNameUtil
{
    private static readonly HashSet<string> ReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON","PRN","AUX","NUL","COM1","COM2","COM3","COM4","COM5","COM6","COM7","COM8","COM9",
        "LPT1","LPT2","LPT3","LPT4","LPT5","LPT6","LPT7","LPT8","LPT9"
    };

    private static readonly char[] Invalid = Path.GetInvalidFileNameChars().Concat("<>:\"/\\|?*".ToCharArray()).Distinct().ToArray();

    public static string Sanitize(string? name, string fallback = "download")
    {
        if (string.IsNullOrWhiteSpace(name)) return fallback;
        name = name.Trim();
        // never allow directory components from remote-supplied names
        int slash = name.LastIndexOfAny(new[] { '/', '\\' });
        if (slash >= 0) name = name[(slash + 1)..];
        var sb = new StringBuilder(name.Length);
        foreach (var c in name) sb.Append(c < 32 || Array.IndexOf(Invalid, c) >= 0 ? '_' : c);
        var s = sb.ToString().TrimEnd('.', ' ').TrimStart(' ');
        if (s.Length == 0 || s.All(c => c == '.' || c == '_')) return fallback;
        var baseName = s.Contains('.') ? s[..s.IndexOf('.')] : s;
        if (ReservedNames.Contains(baseName)) s = "_" + s;
        if (s.Length > 180)
        {
            var ext = Path.GetExtension(s);
            if (ext.Length > 20) ext = ext[..20];
            s = s[..(180 - ext.Length)] + ext;
        }
        return s;
    }

    /// <summary>Best-effort file name from a URL.</summary>
    public static string FromUri(Uri uri)
    {
        string name = "";
        var path = uri.AbsolutePath;
        var last = path.TrimEnd('/');
        int i = last.LastIndexOf('/');
        if (i >= 0) last = last[(i + 1)..];
        try { name = Uri.UnescapeDataString(last); } catch { name = last; }
        if (string.IsNullOrWhiteSpace(name) || (!name.Contains('.') && uri.Query.Length > 1))
        {
            foreach (var kv in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var eq = kv.IndexOf('=');
                if (eq <= 0) continue;
                var k = kv[..eq].ToLowerInvariant();
                if (k is "filename" or "file" or "name" or "fn")
                {
                    try { var v = Uri.UnescapeDataString(kv[(eq + 1)..].Replace('+', ' ')); if (!string.IsNullOrWhiteSpace(v)) { name = v; break; } } catch { }
                }
            }
        }
        if (string.IsNullOrWhiteSpace(name)) name = uri.Host;
        return Sanitize(name, "download");
    }

    /// <summary>"name.ext" -> "name (1).ext" until <paramref name="isTaken"/> says it is free.</summary>
    public static string MakeUnique(string dir, string fileName, Func<string, bool>? isTaken = null)
    {
        bool Taken(string n)
        {
            var full = Path.Combine(dir, n);
            return File.Exists(full) || File.Exists(full + ".part") || Directory.Exists(full) || (isTaken?.Invoke(full) ?? false);
        }
        if (!Taken(fileName)) return fileName;
        var ext = Path.GetExtension(fileName);
        var stem = Path.GetFileNameWithoutExtension(fileName);
        // keep ".tar.gz" style double extensions together
        if (stem.EndsWith(".tar", StringComparison.OrdinalIgnoreCase)) { ext = ".tar" + ext; stem = stem[..^4]; }
        for (int n = 1; n < 100000; n++)
        {
            var cand = $"{stem} ({n}){ext}";
            if (!Taken(cand)) return cand;
        }
        return $"{stem} ({Guid.NewGuid():N}){ext}";
    }

    public static string SanitizeFolderName(string? name, string fallback = "Package")
    {
        if (string.IsNullOrWhiteSpace(name)) return fallback;
        var sb = new StringBuilder();
        foreach (var c in name.Trim()) sb.Append(c < 32 || Array.IndexOf(Invalid, c) >= 0 ? '_' : c);
        var s = sb.ToString().Trim().TrimEnd('.', ' ');
        if (s.Length == 0 || s.All(c => c == '.')) return fallback;
        if (ReservedNames.Contains(s)) s = "_" + s;
        return s.Length > 120 ? s[..120].TrimEnd('.', ' ') : s;
    }

    private static readonly Dictionary<string, FileCategory> CategoryMap = BuildCategories();

    private static Dictionary<string, FileCategory> BuildCategories()
    {
        var d = new Dictionary<string, FileCategory>(StringComparer.OrdinalIgnoreCase);
        void Add(FileCategory c, string exts) { foreach (var e in exts.Split(' ', StringSplitOptions.RemoveEmptyEntries)) d[e] = c; }
        Add(FileCategory.Video, "mp4 mkv avi mov wmv flv webm m4v mpg mpeg ts m2ts 3gp ogv vob");
        Add(FileCategory.Audio, "mp3 flac wav aac ogg m4a wma opus aiff alac mid");
        Add(FileCategory.Image, "jpg jpeg png gif bmp webp tiff tif svg ico heic avif psd raw");
        Add(FileCategory.Archive, "zip rar 7z tar gz bz2 xz tgz cab iso z01 r00 r01 001 lz zst");
        Add(FileCategory.Document, "pdf doc docx xls xlsx ppt pptx txt rtf odt ods epub mobi csv md");
        Add(FileCategory.Executable, "exe msi bat cmd ps1 apk dmg deb rpm msix appx jar");
        Add(FileCategory.Torrent, "torrent");
        return d;
    }

    public static FileCategory CategoryOf(string? fileName)
    {
        var ext = Path.GetExtension(fileName ?? "").TrimStart('.');
        return ext.Length > 0 && CategoryMap.TryGetValue(ext, out var c) ? c : FileCategory.Other;
    }

    public static bool HasKnownFileExtension(string? fileOrPath)
    {
        var ext = Path.GetExtension(fileOrPath ?? "").TrimStart('.');
        return ext.Length > 0 && CategoryMap.ContainsKey(ext);
    }
}

public static class Crc32Util
{
    private static readonly uint[] Table = Make();
    private static uint[] Make()
    {
        var t = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            uint c = i;
            for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            t[i] = c;
        }
        return t;
    }

    public static uint Update(uint crc, ReadOnlySpan<byte> data)
    {
        crc = ~crc;
        foreach (var b in data) crc = Table[(crc ^ b) & 0xFF] ^ (crc >> 8);
        return ~crc;
    }
}
