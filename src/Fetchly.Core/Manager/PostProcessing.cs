using System.Security.Cryptography;
using System.Text.RegularExpressions;
using SharpCompress.Archives;
using SharpCompress.Common;
using SharpCompress.Readers;

namespace Fetchly.Core;

public static class HashVerifier
{
    /// <summary>Parses "sha256:ab12.." / "md5=.." / bare hex (guessed by length).</summary>
    public static bool TryParse(string? spec, out string algo, out string hex)
    {
        algo = hex = "";
        if (string.IsNullOrWhiteSpace(spec)) return false;
        spec = spec.Trim();
        var m = Regex.Match(spec, @"^(md5|sha-?1|sha-?256|sha-?512|crc-?32)\s*[:=]\s*([0-9a-fA-F]+)$", RegexOptions.IgnoreCase);
        if (m.Success)
        {
            algo = m.Groups[1].Value.ToLowerInvariant().Replace("-", "");
            hex = m.Groups[2].Value.ToLowerInvariant();
        }
        else if (Regex.IsMatch(spec, "^[0-9a-fA-F]+$"))
        {
            hex = spec.ToLowerInvariant();
            algo = hex.Length switch { 8 => "crc32", 32 => "md5", 40 => "sha1", 64 => "sha256", 128 => "sha512", _ => "" };
        }
        if (algo.Length == 0) return false;
        int want = algo switch { "crc32" => 8, "md5" => 32, "sha1" => 40, "sha256" => 64, "sha512" => 128, _ => -1 };
        return hex.Length == want;
    }

    public static async Task<string> ComputeAsync(string path, string algo, CancellationToken ct, Action<double>? progress = null)
    {
        await using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        var buf = new byte[1024 * 1024];
        long total = fs.Length, done = 0;
        if (algo == "crc32")
        {
            uint crc = 0;
            int n;
            while ((n = await fs.ReadAsync(buf, ct).ConfigureAwait(false)) > 0)
            {
                crc = Crc32Util.Update(crc, buf.AsSpan(0, n));
                done += n; if (total > 0) progress?.Invoke((double)done / total);
            }
            return crc.ToString("x8");
        }
        using HashAlgorithm h = algo switch
        {
            "md5" => MD5.Create(),
            "sha1" => SHA1.Create(),
            "sha256" => SHA256.Create(),
            "sha512" => SHA512.Create(),
            _ => throw new ArgumentException("Unknown hash " + algo)
        };
        int r;
        while ((r = await fs.ReadAsync(buf, ct).ConfigureAwait(false)) > 0)
        {
            h.TransformBlock(buf, 0, r, null, 0);
            done += r; if (total > 0) progress?.Invoke((double)done / total);
        }
        h.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
        return Convert.ToHexString(h.Hash!).ToLowerInvariant();
    }

    public static async Task<(bool ok, string actual)> VerifyAsync(string path, string spec, CancellationToken ct, Action<double>? progress = null)
    {
        if (!TryParse(spec, out var algo, out var expected)) return (true, "");
        var actual = await ComputeAsync(path, algo, ct, progress).ConfigureAwait(false);
        return (actual == expected, actual);
    }
}

public sealed class ExtractResult
{
    public bool Success { get; set; }
    public string? Error { get; set; }
    public int FileCount { get; set; }
    public bool PasswordProblem { get; set; }
    public List<string> Volumes { get; } = new();
}

public static class Extractor
{
    private static readonly Regex PartRar = new(@"^(?<base>.+)\.part(?<n>\d+)\.rar$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex OldRarVol = new(@"^(?<base>.+)\.r(?<n>\d{2,3})$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex NumberedSplit = new(@"^(?<base>.+)\.(?<n>\d{3})$", RegexOptions.Compiled);
    private static readonly Regex ZipSplit = new(@"^(?<base>.+)\.z(?<n>\d{2})$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly string[] SingleExt = { ".zip", ".rar", ".7z", ".tar", ".gz", ".tgz", ".bz2", ".xz", ".tbz2", ".lz" };

    public static bool IsArchive(string fileName)
    {
        var n = Path.GetFileName(fileName);
        if (PartRar.IsMatch(n) || OldRarVol.IsMatch(n) || NumberedSplit.IsMatch(n) || ZipSplit.IsMatch(n)) return true;
        return SingleExt.Any(e => n.EndsWith(e, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Group key shared by all volumes of one archive (lower-cased, directory included).</summary>
    public static string ArchiveKey(string path)
    {
        var dir = Path.GetDirectoryName(path) ?? "";
        var n = Path.GetFileName(path);
        string baseName;
        Match m;
        if ((m = PartRar.Match(n)).Success) baseName = m.Groups["base"].Value;
        else if ((m = OldRarVol.Match(n)).Success) baseName = m.Groups["base"].Value;
        else if (n.EndsWith(".rar", StringComparison.OrdinalIgnoreCase)) baseName = n[..^4];
        else if ((m = ZipSplit.Match(n)).Success) baseName = m.Groups["base"].Value;
        else if ((m = NumberedSplit.Match(n)).Success) baseName = m.Groups["base"].Value;     // x.7z.001 -> x.7z
        else baseName = n;
        return Path.Combine(dir, baseName).ToLowerInvariant();
    }

    /// <summary>File name with multi-part markers and the extension removed (original casing).</summary>
    public static string ArchiveBaseName(string fileName)
    {
        var n = Path.GetFileName(fileName);
        Match m;
        if ((m = PartRar.Match(n)).Success) return m.Groups["base"].Value;
        if ((m = OldRarVol.Match(n)).Success) return m.Groups["base"].Value;
        if ((m = ZipSplit.Match(n)).Success) return m.Groups["base"].Value;
        string b;
        if ((m = NumberedSplit.Match(n)).Success) b = m.Groups["base"].Value;      // x.7z.001 -> x.7z
        else b = n;
        var ext = Path.GetExtension(b);
        bool realExt = ext.Length is > 1 and <= 6 && ext.Skip(1).All(char.IsLetterOrDigit)
                       && (FileNameUtil.HasKnownFileExtension(b) || ext.Length <= 5 && !ext.Skip(1).All(char.IsDigit));
        if (realExt) b = b[..^ext.Length];
        if (b.EndsWith(".tar", StringComparison.OrdinalIgnoreCase)) b = b[..^4];
        return b;
    }

    /// <summary>True when this file is the one to hand to the extractor for its archive set.</summary>
    public static bool IsFirstVolume(string fileName, IEnumerable<string> siblingFileNames)
    {
        var n = Path.GetFileName(fileName);
        var sib = siblingFileNames.Select(Path.GetFileName).ToList();
        Match m;
        if ((m = PartRar.Match(n)).Success)
        {
            // part1/part01/part001 only
            return int.Parse(m.Groups["n"].Value) == 1;
        }
        if (OldRarVol.IsMatch(n)) return false;
        if (n.EndsWith(".rar", StringComparison.OrdinalIgnoreCase)) return true;
        if (ZipSplit.IsMatch(n)) return false;
        if ((m = NumberedSplit.Match(n)).Success) return m.Groups["n"].Value == "001";
        return SingleExt.Any(e => n.EndsWith(e, StringComparison.OrdinalIgnoreCase));
    }

    public static ExtractResult Extract(string archivePath, string destDir, IReadOnlyList<string> passwords,
        CancellationToken ct, Action<double>? progress = null)
    {
        var result = new ExtractResult();
        string? tempJoined = null;
        try
        {
            if (!File.Exists(archivePath)) { result.Error = "Archive not found"; return result; }
            Directory.CreateDirectory(destDir);
            var fileName = Path.GetFileName(archivePath);
            var dir = Path.GetDirectoryName(archivePath)!;
            string openPath = archivePath;

            // HJSplit-style "name.ext.001, .002 ..." → join first, then open
            var ns = NumberedSplit.Match(fileName);
            if (ns.Success)
            {
                var parts = Directory.GetFiles(dir, ns.Groups["base"].Value + ".*")
                    .Where(f => NumberedSplit.IsMatch(Path.GetFileName(f)) && NumberedSplit.Match(Path.GetFileName(f)).Groups["base"].Value.Equals(ns.Groups["base"].Value, StringComparison.OrdinalIgnoreCase))
                    .OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToList();
                result.Volumes.AddRange(parts);
                tempJoined = Path.Combine(destDir, "." + Guid.NewGuid().ToString("N") + Path.GetExtension(ns.Groups["base"].Value));
                using (var outFs = File.Create(tempJoined))
                    foreach (var p in parts) { using var inFs = File.OpenRead(p); inFs.CopyTo(outFs); }
                openPath = tempJoined;
            }
            else
            {
                var pr = PartRar.Match(fileName);
                var baseName = pr.Success ? pr.Groups["base"].Value : (fileName.EndsWith(".rar", StringComparison.OrdinalIgnoreCase) ? fileName[..^4] : null);
                if (baseName != null)
                {
                    foreach (var f in Directory.GetFiles(dir))
                    {
                        var n = Path.GetFileName(f);
                        var m1 = PartRar.Match(n); var m2 = OldRarVol.Match(n);
                        if ((m1.Success && m1.Groups["base"].Value.Equals(baseName, StringComparison.OrdinalIgnoreCase))
                            || (m2.Success && m2.Groups["base"].Value.Equals(baseName, StringComparison.OrdinalIgnoreCase))
                            || n.Equals(baseName + ".rar", StringComparison.OrdinalIgnoreCase))
                            result.Volumes.Add(f);
                    }
                }
                if (result.Volumes.Count == 0) result.Volumes.Add(archivePath);
            }

            var attempts = new List<string?> { null };
            attempts.AddRange(passwords.Where(p => !string.IsNullOrEmpty(p)));
            Exception? last = null;
            foreach (var pw in attempts)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    result.FileCount = ExtractWith(openPath, destDir, pw, ct, progress);
                    result.Success = true;
                    return result;
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) when (LooksLikePasswordProblem(ex))
                {
                    last = ex;
                    result.PasswordProblem = true;
                }
            }
            result.Error = last != null ? "Password required or wrong password" : "Extraction failed";
            return result;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            result.Error = ex.Message;
            return result;
        }
        finally
        {
            if (tempJoined != null) { try { File.Delete(tempJoined); } catch { } }
        }
    }

    private static bool LooksLikePasswordProblem(Exception ex)
    {
        if (ex is SharpCompress.Common.CryptographicException or System.Security.Cryptography.CryptographicException) return true;
        var m = ex.Message;
        return m.Contains("password", StringComparison.OrdinalIgnoreCase) || m.Contains("encrypted", StringComparison.OrdinalIgnoreCase)
               || m.Contains("Checksum", StringComparison.OrdinalIgnoreCase) || m.Contains("CRC", StringComparison.OrdinalIgnoreCase);
    }

    private static int ExtractWith(string path, string destDir, string? password, CancellationToken ct, Action<double>? progress)
    {
        var opts = new ReaderOptions { Password = password, LookForHeader = true };
        var fullDest = Path.GetFullPath(destDir);
        if (!fullDest.EndsWith(Path.DirectorySeparatorChar)) fullDest += Path.DirectorySeparatorChar;
        int count = 0;

        using var archive = ArchiveFactory.OpenArchive(path, opts);
        var entries = archive.Entries.Where(e => !e.IsDirectory).ToList();
        long totalSize = entries.Sum(e => Math.Max(0, e.Size));
        long done = 0;
        foreach (var entry in archive.Entries)
        {
            ct.ThrowIfCancellationRequested();
            var key = entry.Key?.Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar);
            if (string.IsNullOrEmpty(key)) continue;
            var dest = Path.GetFullPath(Path.Combine(fullDest, key));
            if (!dest.StartsWith(fullDest, StringComparison.OrdinalIgnoreCase))
            {
                Log.Warn($"Skipped unsafe archive entry '{entry.Key}'");        // zip-slip guard
                continue;
            }
            if (entry.IsDirectory) { Directory.CreateDirectory(dest); continue; }
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            using (var src = entry.OpenEntryStream())
            using (var dst = File.Create(dest))
            {
                var buf = new byte[256 * 1024];
                int n;
                while ((n = src.Read(buf, 0, buf.Length)) > 0)
                {
                    ct.ThrowIfCancellationRequested();
                    dst.Write(buf, 0, n);
                    done += n;
                    if (totalSize > 0) progress?.Invoke(Math.Min(1.0, (double)done / totalSize));
                }
            }
            try { if (entry.LastModifiedTime is { } t && t.Year > 1980) File.SetLastWriteTime(dest, t); } catch { }
            count++;
        }
        return count;
    }
}

/// <summary>Runs extraction for a finished package.</summary>
public static class PackageProcessor
{
    public static async Task<(bool ok, string status)> ExtractPackageAsync(DownloadPackage pkg, AppSettings s, CancellationToken ct, Action<string>? onStatus = null)
    {
        DownloadItem[] items;
        lock (pkg.Items) items = pkg.Items.Where(i => i.State == DownloadState.Finished && !string.IsNullOrEmpty(i.TargetPath)).ToArray();
        var paths = items.Select(i => i.TargetPath!).Where(File.Exists).ToList();
        var archives = paths.Where(p => Extractor.IsArchive(p)).ToList();
        if (archives.Count == 0) return (true, "");

        var groups = archives.GroupBy(Extractor.ArchiveKey).ToList();
        var passwords = new List<string>();
        passwords.AddRange(pkg.Passwords);
        passwords.AddRange(s.ExtractPasswords);
        passwords = passwords.Where(p => !string.IsNullOrEmpty(p)).Distinct().ToList();

        int okSets = 0, failSets = 0, totalFiles = 0;
        string? lastError = null;
        foreach (var g in groups)
        {
            ct.ThrowIfCancellationRequested();
            var files = g.ToList();
            var first = files.FirstOrDefault(f => Extractor.IsFirstVolume(f, files));
            if (first == null) continue;
            var dir = Path.GetDirectoryName(first)!;
            var dest = s.ExtractToSubfolder ? Path.Combine(dir, FileNameUtil.SanitizeFolderName(Extractor.ArchiveBaseName(Path.GetFileName(first)))) : dir;
            onStatus?.Invoke($"Extracting {Path.GetFileName(first)}…");
            var res = await Task.Run(() => Extractor.Extract(first, dest, passwords, ct, p => onStatus?.Invoke($"Extracting {Path.GetFileName(first)} {p:P0}")), ct).ConfigureAwait(false);
            if (res.Success)
            {
                okSets++; totalFiles += res.FileCount;
                if (s.ExtractDeleteArchives)
                {
                    foreach (var v in res.Volumes.Concat(files).Distinct(StringComparer.OrdinalIgnoreCase))
                        try { File.Delete(v); } catch { }
                }
            }
            else { failSets++; lastError = res.Error; Log.Warn($"Extraction of {first} failed: {res.Error}"); }
        }
        if (okSets + failSets == 0) return (true, "");
        if (failSets > 0) return (false, $"Extraction failed: {lastError}");
        return (true, $"Extracted {totalFiles} file(s)");
    }
}
