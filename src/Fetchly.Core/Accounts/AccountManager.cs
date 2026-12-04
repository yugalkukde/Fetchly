using System.Collections.ObjectModel;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Fetchly.Core;

/// <summary>Stored credentials for a site (HTTP Basic / FTP login). Passwords are DPAPI-encrypted on disk.</summary>
public sealed class Account : ObservableObject
{
    public Guid Id { get; set; } = Guid.NewGuid();

    private string _host = "";
    /// <summary>"example.com" also matches subdomains; "*.example.com" is accepted too.</summary>
    public string HostPattern { get => _host; set => Set(ref _host, value); }
    private string _user = "";
    public string Username { get => _user; set => Set(ref _user, value); }
    public string PasswordEnc { get; set; } = "";
    [JsonIgnore] public string Password { get => Secret.Unprotect(PasswordEnc); set { PasswordEnc = Secret.Protect(value); Raise(); } }
    private bool _enabled = true;
    public bool Enabled { get => _enabled; set => Set(ref _enabled, value); }
    private string? _note;
    public string? Note { get => _note; set => Set(ref _note, value); }

    public bool Matches(string host)
    {
        var p = (HostPattern ?? "").Trim().ToLowerInvariant();
        if (p.StartsWith("*.")) p = p[2..];
        if (p.StartsWith("http://") || p.StartsWith("https://") || p.StartsWith("ftp://"))
            p = Uri.TryCreate(p, UriKind.Absolute, out var u) ? u.Host : p;
        if (p.Length == 0) return false;
        host = host.ToLowerInvariant();
        return host == p || host.EndsWith("." + p);
    }
}

public sealed class AccountManager
{
    private readonly string _path;
    private readonly object _gate = new();
    public ObservableCollection<Account> Accounts { get; } = new();

    public AccountManager(string? path = null)
    {
        _path = path ?? AppPaths.File("accounts.json");
        Load();
    }

    private void Load()
    {
        try
        {
            var text = AtomicFile.ReadAllTextWithBackup(_path);
            if (string.IsNullOrWhiteSpace(text)) return;
            var list = JsonSerializer.Deserialize<List<Account>>(text) ?? new();
            foreach (var a in list) Accounts.Add(a);
        }
        catch (Exception ex) { Log.Error("Could not read accounts", ex); }
    }

    public void Save()
    {
        lock (_gate)
        {
            try { AtomicFile.WriteAllText(_path, JsonSerializer.Serialize(Accounts.ToList(), new JsonSerializerOptions { WriteIndented = true })); }
            catch (Exception ex) { Log.Error("Could not save accounts", ex); }
        }
    }

    public Account? Find(string host)
    {
        if (string.IsNullOrEmpty(host)) return null;
        lock (_gate) return Accounts.ToArray().FirstOrDefault(a => a.Enabled && a.Matches(host));
    }
}
