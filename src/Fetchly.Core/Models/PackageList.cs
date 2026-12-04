using System.Text.Json;

namespace Fetchly.Core;

public enum MoveDirection { Up, Down, Top, Bottom }

/// <summary>
/// An ordered list of packages with a flat, UI-friendly projection (FlatItems) that the DataGrid
/// groups by package. All structural changes go through this class.
/// </summary>
public sealed class PackageList
{
    public object SyncRoot { get; } = new();
    public List<DownloadPackage> Packages { get; } = new();
    public BulkObservableCollection<DownloadItem> FlatItems { get; } = new();

    /// <summary>Raised on the UI thread after FlatItems was rebuilt.</summary>
    public event Action? Changed;
    /// <summary>Raised (any thread) right after a structural change, before the UI rebuild.</summary>
    public event Action? StructureChanged;

    private int _rebuildPending;

    public int ItemCount { get { lock (SyncRoot) return Packages.Sum(p => p.Items.Count); } }

    public DownloadItem[] SnapshotItems()
    {
        lock (SyncRoot) return Packages.SelectMany(p => p.Items).ToArray();
    }

    public DownloadPackage[] SnapshotPackages()
    {
        lock (SyncRoot) return Packages.ToArray();
    }

    public void AddPackage(DownloadPackage pkg)
    {
        lock (SyncRoot)
        {
            if (!Packages.Contains(pkg)) Packages.Add(pkg);
            foreach (var i in pkg.Items) i.Package = pkg;
        }
        Touch();
    }

    public void AddItem(DownloadPackage pkg, DownloadItem item)
    {
        lock (SyncRoot)
        {
            if (!Packages.Contains(pkg)) Packages.Add(pkg);
            lock (pkg.Items) { pkg.Items.Add(item); }
            item.Package = pkg;
        }
        Touch();
    }

    public void AddItems(DownloadPackage pkg, IEnumerable<DownloadItem> items)
    {
        lock (SyncRoot)
        {
            if (!Packages.Contains(pkg)) Packages.Add(pkg);
            lock (pkg.Items)
            {
                foreach (var item in items) { pkg.Items.Add(item); item.Package = pkg; }
            }
        }
        Touch();
    }

    public DownloadPackage? FindPackage(Func<DownloadPackage, bool> predicate)
    {
        lock (SyncRoot) return Packages.FirstOrDefault(predicate);
    }

    /// <summary>Removes items; packages left without items are removed too. Returns removed items.</summary>
    public List<DownloadItem> RemoveItems(IEnumerable<DownloadItem> items)
    {
        var set = new HashSet<DownloadItem>(items);
        var removed = new List<DownloadItem>();
        lock (SyncRoot)
        {
            foreach (var pkg in Packages.ToArray())
            {
                lock (pkg.Items)
                {
                    foreach (var it in pkg.Items.Where(set.Contains).ToArray())
                    {
                        pkg.Items.Remove(it);
                        removed.Add(it);
                    }
                    if (pkg.Items.Count == 0) Packages.Remove(pkg);
                }
            }
        }
        if (removed.Count > 0) Touch();
        return removed;
    }

    public List<DownloadItem> RemovePackages(IEnumerable<DownloadPackage> packages)
    {
        var removed = new List<DownloadItem>();
        lock (SyncRoot)
        {
            foreach (var p in packages)
            {
                if (Packages.Remove(p)) lock (p.Items) removed.AddRange(p.Items);
            }
        }
        if (removed.Count > 0) Touch();
        return removed;
    }

    public void Clear()
    {
        lock (SyncRoot) Packages.Clear();
        Touch();
    }

    /// <summary>Moves a link between packages.</summary>
    public void MoveItemsToPackage(IEnumerable<DownloadItem> items, DownloadPackage target)
    {
        var list = items.ToList();
        lock (SyncRoot)
        {
            foreach (var it in list)
            {
                var from = it.Package;
                if (from == null || from == target) continue;
                lock (from.Items) from.Items.Remove(it);
                lock (target.Items) target.Items.Add(it);
                it.Package = target;
                lock (from.Items) { if (from.Items.Count == 0) Packages.Remove(from); }
            }
            if (!Packages.Contains(target)) Packages.Add(target);
        }
        Touch();
    }

    public void MoveItems(IEnumerable<DownloadItem> items, MoveDirection dir)
    {
        var sel = new HashSet<DownloadItem>(items);
        lock (SyncRoot)
        {
            foreach (var pkg in Packages)
            {
                lock (pkg.Items)
                {
                    var l = pkg.Items;
                    if (!l.Any(sel.Contains)) continue;
                    switch (dir)
                    {
                        case MoveDirection.Top:
                            { var chosen = l.Where(sel.Contains).ToList(); l.RemoveAll(sel.Contains); l.InsertRange(0, chosen); break; }
                        case MoveDirection.Bottom:
                            { var chosen = l.Where(sel.Contains).ToList(); l.RemoveAll(sel.Contains); l.AddRange(chosen); break; }
                        case MoveDirection.Up:
                            for (int i = 1; i < l.Count; i++)
                                if (sel.Contains(l[i]) && !sel.Contains(l[i - 1])) (l[i - 1], l[i]) = (l[i], l[i - 1]);
                            break;
                        case MoveDirection.Down:
                            for (int i = l.Count - 2; i >= 0; i--)
                                if (sel.Contains(l[i]) && !sel.Contains(l[i + 1])) (l[i + 1], l[i]) = (l[i], l[i + 1]);
                            break;
                    }
                }
            }
        }
        Touch();
    }

    public void MovePackages(IEnumerable<DownloadPackage> packages, MoveDirection dir)
    {
        var sel = new HashSet<DownloadPackage>(packages);
        lock (SyncRoot)
        {
            var l = Packages;
            switch (dir)
            {
                case MoveDirection.Top: { var c = l.Where(sel.Contains).ToList(); l.RemoveAll(sel.Contains); l.InsertRange(0, c); break; }
                case MoveDirection.Bottom: { var c = l.Where(sel.Contains).ToList(); l.RemoveAll(sel.Contains); l.AddRange(c); break; }
                case MoveDirection.Up:
                    for (int i = 1; i < l.Count; i++)
                        if (sel.Contains(l[i]) && !sel.Contains(l[i - 1])) (l[i - 1], l[i]) = (l[i], l[i - 1]);
                    break;
                case MoveDirection.Down:
                    for (int i = l.Count - 2; i >= 0; i--)
                        if (sel.Contains(l[i]) && !sel.Contains(l[i + 1])) (l[i + 1], l[i]) = (l[i], l[i + 1]);
                    break;
            }
        }
        Touch();
    }

    /// <summary>Flags the structure as changed and schedules a coalesced rebuild of FlatItems.</summary>
    public void Touch()
    {
        StructureChanged?.Invoke();
        RequestRebuild();
    }

    public void RequestRebuild()
    {
        if (Interlocked.Exchange(ref _rebuildPending, 1) == 1) return;
        UiContext.BeginInvoke(() =>
        {
            Interlocked.Exchange(ref _rebuildPending, 0);
            DownloadItem[] snap;
            lock (SyncRoot)
            {
                snap = Packages.SelectMany(p => { lock (p.Items) return p.Items.ToArray(); }).ToArray();
            }
            FlatItems.ReplaceAll(snap);
            Changed?.Invoke();
        });
    }

    // ---------- persistence ----------

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = false,
        PropertyNameCaseInsensitive = true,
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() }
    };

    private sealed class Snapshot
    {
        public int Version { get; set; } = 1;
        public List<DownloadPackage> Packages { get; set; } = new();
    }

    public string Serialize()
    {
        lock (SyncRoot)
        {
            var snap = new Snapshot { Packages = Packages.ToList() };
            foreach (var p in snap.Packages) Monitor.Enter(p.Items);
            try { return JsonSerializer.Serialize(snap, JsonOpts); }
            finally { foreach (var p in snap.Packages) Monitor.Exit(p.Items); }
        }
    }

    public void Load(string json, bool resetTransientStates)
    {
        var snap = JsonSerializer.Deserialize<Snapshot>(json, JsonOpts) ?? new Snapshot();
        lock (SyncRoot)
        {
            Packages.Clear();
            foreach (var p in snap.Packages)
            {
                if (p.Items.Count == 0) continue;
                foreach (var i in p.Items)
                {
                    i.Package = p;
                    if (resetTransientStates && i.State is DownloadState.Connecting or DownloadState.Downloading
                        or DownloadState.Processing or DownloadState.Waiting)
                        i.State = DownloadState.Queued;
                }
                Packages.Add(p);
            }
        }
        Touch();
    }
}
