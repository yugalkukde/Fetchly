using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Fetchly.Core;

public static class LinkParser
{
    private static readonly Regex UrlRx = new(
        @"(?<![A-Za-z0-9])(?:(?:https?|ftps?)://|www\.|magnet:\?)[^\s<>""'`\[\]{}|\\^]+",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>Finds all http(s)/ftp(s) URLs in arbitrary text (plain text, HTML, logs...).</summary>
    public static List<string> ExtractUrls(string? text)
    {
        var result = new List<string>();
        if (string.IsNullOrWhiteSpace(text)) return result;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match m in UrlRx.Matches(text))
        {
            var u = TrimUrl(m.Value);
            if (u.Contains("&amp;", StringComparison.OrdinalIgnoreCase)) u = WebUtility.HtmlDecode(u);
            if (u.StartsWith("www.", StringComparison.OrdinalIgnoreCase)) u = "http://" + u;
            var n = Normalize(u, out var user, out _);
            if (n == null) continue;
            // keep credentials that were typed into the URL – they are moved into the link later by the grabber
            var keep = user != null ? new Uri(u).AbsoluteUri : n;
            if (seen.Add(keep)) result.Add(keep);
        }
        return result;
    }

    private static string TrimUrl(string u)
    {
        while (u.Length > 0)
        {
            char c = u[^1];
            if (c is '.' or ',' or ';' or ':' or '!' or '?' or '\'' or '"' or '*') { u = u[..^1]; continue; }
            if (c == ')' && u.Count(x => x == ')') > u.Count(x => x == '(')) { u = u[..^1]; continue; }
            if (c == ']' ) { u = u[..^1]; continue; }
            break;
        }
        return u;
    }

    /// <summary>
    /// Validates and normalises a URL: only http/https/ftp/ftps, host lower-cased, credentials moved out of the URL.
    /// Returns null for anything else.
    /// </summary>
    public static string? Normalize(string? url, out string? user, out string? password)
    {
        user = password = null;
        if (string.IsNullOrWhiteSpace(url)) return null;
        url = url.Trim();
        if (url.StartsWith("magnet:", StringComparison.OrdinalIgnoreCase)) return TorrentLinks.TryParseMagnet(url, out _) ? url : null;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u)) return null;
        var scheme = u.Scheme.ToLowerInvariant();
        if (scheme is not ("http" or "https" or "ftp" or "ftps")) return null;
        if (string.IsNullOrEmpty(u.Host)) return null;
        if (!string.IsNullOrEmpty(u.UserInfo))
        {
            var parts = u.UserInfo.Split(':', 2);
            user = SafeUnescape(parts[0]);
            password = parts.Length > 1 ? SafeUnescape(parts[1]) : "";
            var b = new UriBuilder(u) { UserName = "", Password = "" };
            return b.Uri.AbsoluteUri;
        }
        return u.AbsoluteUri;
    }

    private static string SafeUnescape(string s) { try { return Uri.UnescapeDataString(s); } catch { return s; } }
}

public static class ArchiveNaming
{
    private static readonly Regex Sep = new(@"[._\-\s]+", RegexOptions.Compiled);

    /// <summary>Name without extension and without multi-part markers ("a.part2.rar" -> "a").</summary>
    public static string BaseName(string fileName) => Extractor.ArchiveBaseName(fileName);

    /// <summary>Key used to group related files into one package.</summary>
    public static string GroupKey(string fileName)
    {
        var b = BaseName(fileName);
        b = Sep.Replace(b, " ").Trim().ToLowerInvariant();
        return b.Length == 0 ? fileName.ToLowerInvariant() : b;
    }

    public static string PackageName(string fileName)
    {
        var b = BaseName(fileName).Trim();
        return b.Length == 0 ? fileName : b;
    }
}

/// <summary>Imports links from files (.crawljob, .txt, .html, .metalink, ...).</summary>
public static class LinkImport
{
    private const long MaxFile = 20 * 1024 * 1024;

    public static List<AddLinksRequest> FromFile(string path)
    {
        var fi = new FileInfo(path);
        if (!fi.Exists) throw new FileNotFoundException("File not found", path);
        if (fi.Length > MaxFile) throw new IOException("File is too large to import");
        if (fi.Extension.Equals(".torrent", StringComparison.OrdinalIgnoreCase)) return new List<AddLinksRequest> { new() { TorrentFiles = { path } } };
        var text = File.ReadAllText(path);
        if (fi.Extension.Equals(".crawljob", StringComparison.OrdinalIgnoreCase)) return ParseCrawlJob(text);
        return new List<AddLinksRequest> { new() { Text = text } };
    }

    public static bool IsImportable(string path)
    {
        var e = Path.GetExtension(path).ToLowerInvariant();
        return e is ".txt" or ".crawljob" or ".torrent" or ".html" or ".htm" or ".url" or ".metalink" or ".meta4" or ".lst" or ".csv" or ".log" or ".md";
    }

    /// <summary>JDownloader folder-watch format: JSON (array or object) or the legacy key=value format.</summary>
    public static List<AddLinksRequest> ParseCrawlJob(string text)
    {
        var res = new List<AddLinksRequest>();
        text = text.TrimStart('﻿').Trim();
        if (text.StartsWith('[') || text.StartsWith('{'))
        {
            try
            {
                using var doc = JsonDocument.Parse(text, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
                if (doc.RootElement.ValueKind == JsonValueKind.Array)
                    foreach (var e in doc.RootElement.EnumerateArray()) if (e.ValueKind == JsonValueKind.Object) res.Add(FromJson(e));
                else if (doc.RootElement.ValueKind == JsonValueKind.Object) res.Add(FromJson(doc.RootElement));
                return res;
            }
            catch (JsonException) { /* fall through to legacy */ }
        }
        // legacy:  key=value lines, entries separated by "->NEW ENTRY<-"
        foreach (var block in Regex.Split(text, @"->NEW ENTRY<-"))
        {
            if (string.IsNullOrWhiteSpace(block)) continue;
            var props = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var line in block.Split('\n'))
            {
                var l = line.Trim();
                int i = l.IndexOf('=');
                if (i > 0 && !l.StartsWith('#')) props[l[..i].Trim()] = l[(i + 1)..].Trim();
            }
            if (props.Count == 0) continue;
            res.Add(FromProps(k => props.TryGetValue(k, out var v) ? v : null));
        }
        if (res.Count == 0) res.Add(new AddLinksRequest { Text = text });
        return res;
    }

    private static AddLinksRequest FromJson(JsonElement e)
    {
        string? Get(string name)
        {
            foreach (var p in e.EnumerateObject())
                if (p.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                    return p.Value.ValueKind switch
                    {
                        JsonValueKind.String => p.Value.GetString(),
                        JsonValueKind.True => "true",
                        JsonValueKind.False => "false",
                        JsonValueKind.Number => p.Value.GetRawText(),
                        JsonValueKind.Array => string.Join("\n", p.Value.EnumerateArray().Select(x => x.ToString())),
                        _ => null
                    };
            return null;
        }
        return FromProps(Get);
    }

    private static bool? Bool(string? v) => v == null ? null : v.Equals("true", StringComparison.OrdinalIgnoreCase) ? true : v.Equals("false", StringComparison.OrdinalIgnoreCase) ? false : null;

    private static AddLinksRequest FromProps(Func<string, string?> get)
    {
        var r = new AddLinksRequest
        {
            Text = get("text") ?? "",
            PackageName = get("packageName"),
            Folder = get("downloadFolder"),
            Comment = get("comment"),
            Source = "Folder watch"
        };
        r.AutoStart = Bool(get("autoStart")) ?? false;
        r.ForceStart = Bool(get("forcedStart")) ?? false;
        r.Extract = Bool(get("extractAfterDownload"));
        r.Enabled = Bool(get("enabled")) ?? true;
        r.DeepAnalyse = Bool(get("deepAnalyseEnabled")) ?? true;
        r.AutoConfirm = r.AutoStart || r.ForceStart;
        var pw = get("extractPasswords") ?? get("passwords");
        if (!string.IsNullOrWhiteSpace(pw)) r.Password = pw.Replace("[", "").Replace("]", "").Replace("\"", "").Trim();
        var prio = get("priority")?.ToUpperInvariant();
        r.Priority = prio switch { "HIGHEST" => LinkPriority.Highest, "HIGHER" or "HIGH" => LinkPriority.High, "LOW" or "LOWER" => LinkPriority.Low, "LOWEST" => LinkPriority.Lowest, _ => LinkPriority.Normal };
        return r;
    }
}
