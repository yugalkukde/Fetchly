using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using Fetchly.App.Services;
using Fetchly.Core;
using static Fetchly.App.Views.UiHelpers;

namespace Fetchly.App.Views;

public partial class DownloadsView : UserControl
{
    private MainViewModel VM => (MainViewModel)DataContext;
    private DownloadManager Manager => VM.Manager;
    private DownloadItem? _detailsItem;

    public DownloadsView()
    {
        InitializeComponent();
        Loaded += (_, _) =>
        {
            VM.PropertyChanged += OnVmChanged;
            UpdateEmpty();
            UpdateQueueButtons();
        };
    }

    private void OnVmChanged(object? s, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.DownloadCount)) UpdateEmpty();
        if (e.PropertyName == nameof(MainViewModel.QueueRunning)) UpdateQueueButtons();
    }

    private void UpdateEmpty() => EmptyState.Visibility = VM.DownloadCount == 0 ? Visibility.Visible : Visibility.Collapsed;
    private void UpdateQueueButtons()
    {
        StartButton.IsEnabled = !VM.QueueRunning;
        StopButton.IsEnabled = VM.QueueRunning || Manager.RunningCount > 0;
    }

    // ---------------------------------------------------------------- toolbar

    private void Add_Click(object sender, RoutedEventArgs e) => VM.ShowAddLinks?.Invoke(null);
    private void Start_Click(object sender, RoutedEventArgs e) => Manager.Start();
    private void Stop_Click(object sender, RoutedEventArgs e) => Manager.Stop();

    private void RetryFailed_Click(object sender, RoutedEventArgs e)
    {
        var failed = Manager.List.SnapshotItems().Where(i => i.State is DownloadState.Failed or DownloadState.Offline).ToList();
        if (failed.Count == 0) { VM.Toast("No failed downloads"); return; }
        Manager.StartItems(failed);
    }

    private void ClearFinished_Click(object sender, RoutedEventArgs e) => Manager.ClearFinished();

    // ---------------------------------------------------------------- selection & details

    private void Grid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var sel = Selected(ItemsGrid);
        var item = sel.Count == 1 ? sel[0] : null;
        if (_detailsItem != null) _detailsItem.PropertyChanged -= OnDetailsItemChanged;
        _detailsItem = item;
        if (item != null) item.PropertyChanged += OnDetailsItemChanged;
        DetailsPanel.DataContext = item;
        DetailsPanel.Visibility = item != null && VM.Settings.DetailsPanelVisible ? Visibility.Visible : Visibility.Collapsed;
        RefreshDetails();
    }

    private void OnDetailsItemChanged(object? s, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(DownloadItem.TargetPath) or nameof(DownloadItem.ResumeSupported) or nameof(DownloadItem.State))
            Dispatcher.BeginInvoke(RefreshDetails);
    }

    private void RefreshDetails()
    {
        var i = _detailsItem;
        if (i == null) return;
        SavePathText.Text = i.TargetPath ?? i.Package?.Folder ?? "";
        ResumeRun.Text = i.State == DownloadState.Queued && i.TotalSize < 0 ? "unknown" : (i.ResumeSupported ? "resumable" : "not resumable");
    }

    // ---------------------------------------------------------------- mouse / keyboard

    private void Grid_PreviewRightDown(object sender, MouseButtonEventArgs e) => SelectRowUnderMouse(ItemsGrid, e);

    private void Grid_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        var row = FindAncestor<DataGridRow>(e.OriginalSource as DependencyObject);
        if (row?.Item is not DownloadItem i) return;
        if (FindAncestor<CheckBox>(e.OriginalSource as DependencyObject) != null) return;
        if (i.State == DownloadState.Finished) Shell.OpenFile(i.TargetPath);
        else if (i.State is DownloadState.Stopped or DownloadState.Failed or DownloadState.Queued) Manager.StartItems(new[] { i });
        else if (i.IsActive) Manager.StopItems(new[] { i });
    }

    private void Grid_KeyDown(object sender, KeyEventArgs e)
    {
        var sel = Selected(ItemsGrid);
        if (e.Key == Key.Delete && sel.Count > 0) { RemoveItems(sel, false); e.Handled = true; }
        else if (e.Key == Key.Enter && sel.Count == 1 && sel[0].State == DownloadState.Finished) { Shell.OpenFile(sel[0].TargetPath); e.Handled = true; }
        else if (e.Key == Key.Space && sel.Count > 0)
        {
            if (sel.Any(i => i.IsActive)) Manager.StopItems(sel); else Manager.StartItems(sel);
            e.Handled = true;
        }
    }

    private void EnabledCheck_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: DownloadItem i }) Manager.SetEnabled(new[] { i }, i.Enabled);
        e.Handled = true;
    }

    private void Grid_ButtonClick(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is Button { Tag: DownloadPackage pkg } b)
        {
            ShowPackageMenu(pkg, b);
            e.Handled = true;
        }
    }

    // ---------------------------------------------------------------- menus

    private void Grid_RightUp(object sender, MouseButtonEventArgs e)
    {
        var src = e.OriginalSource as DependencyObject;
        ContextMenu? menu = null;
        bool inRow = FindAncestor<DataGridRow>(src) != null;
        if (!inRow && FindAncestor<GroupItem>(src) != null && PackageAt(src) is { } pkg) menu = BuildPackageMenu(pkg);
        else if (inRow) { var sel = Selected(ItemsGrid); if (sel.Count > 0) menu = BuildItemMenu(sel); }
        if (menu == null) return;
        menu.PlacementTarget = ItemsGrid;
        menu.Placement = PlacementMode.MousePoint;
        menu.IsOpen = true;
        e.Handled = true;
    }

    private void ShowPackageMenu(DownloadPackage pkg, FrameworkElement target)
    {
        var menu = BuildPackageMenu(pkg);
        menu.PlacementTarget = target;
        menu.Placement = PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    private ContextMenu BuildItemMenu(List<DownloadItem> sel)
    {
        var one = sel.Count == 1 ? sel[0] : null;
        bool anyUnfinished = sel.Any(i => i.State != DownloadState.Finished);
        bool anyActive = sel.Any(i => i.IsActive);
        bool anyDisabled = sel.Any(i => !i.Enabled);
        var m = new ContextMenu();
        m.Items.Add(Mi(anyActive ? "Resume / restart" : "Start", "", () => Manager.StartItems(sel), anyUnfinished));
        m.Items.Add(Mi("Force start (ignore limits)", "", () => Manager.ForceStart(sel), anyUnfinished));
        m.Items.Add(Mi("Stop", "", () => Manager.StopItems(sel), anyActive || sel.Any(i => i.State is DownloadState.Queued or DownloadState.Waiting)));
        if (one != null)
            m.Items.Add(Mi("Stop queue after this download", "", () => one.StopMark = !one.StopMark, one.State != DownloadState.Finished, true, one.StopMark));
        m.Items.Add(new Separator());
        m.Items.Add(Mi(anyDisabled ? "Enable" : "Disable", anyDisabled ? "" : "", () => Manager.SetEnabled(sel, anyDisabled)));
        var prio = new List<object>();
        foreach (var p in new[] { LinkPriority.Highest, LinkPriority.High, LinkPriority.Normal, LinkPriority.Low, LinkPriority.Lowest })
        {
            var pp = p;
            prio.Add(Mi(PriorityLabel(p), null, () => Manager.SetPriority(sel, pp), true, true, sel.All(i => i.Priority == p)));
        }
        m.Items.Add(Sub("Priority", "", prio.ToArray()));
        m.Items.Add(Sub("Move", "",
            Mi("To top", "", () => Reorder(sel, MoveDirection.Top)),
            Mi("Up", "", () => Reorder(sel, MoveDirection.Up)),
            Mi("Down", "", () => Reorder(sel, MoveDirection.Down)),
            Mi("To bottom", "", () => Reorder(sel, MoveDirection.Bottom))));
        var torrents = sel.Where(i => i.Kind == DownloadKind.Torrent).ToList();
        if (torrents.Count > 0)
        {
            m.Items.Add(new Separator());
            var finishedTorrents = torrents.Where(i => i.State == DownloadState.Finished).ToList();
            bool seedingNow = torrents.Any(i => Manager.IsItemRunning(i) && i.IsSeeding);
            m.Items.Add(Mi(seedingNow ? "Stop seeding" : "Start seeding", seedingNow ? "\uE71A" : "\uE768",
                () => { if (seedingNow) Manager.StopSeeding(finishedTorrents); else Manager.StartSeeding(finishedTorrents); }, finishedTorrents.Count > 0));
            m.Items.Add(Mi("Seeding rules…", "\uE713", () => EditSeedRules(torrents)));
            m.Items.Add(Mi("Choose files to download…", "\uE8B7", () => ChooseTorrentFiles(one!), one is { Kind: DownloadKind.Torrent } && one.State != DownloadState.Finished));
            m.Items.Add(Mi("Copy magnet link", "\uE8C8", () => CopyText(MagnetOf(one!)), one is { Kind: DownloadKind.Torrent }));
        }
        m.Items.Add(new Separator());
        m.Items.Add(Mi("Open file", "", () => Shell.OpenFile(one?.TargetPath), one is { State: DownloadState.Finished }));
        m.Items.Add(Mi("Show in folder", "", () => Shell.OpenFolder(one?.TargetPath ?? one?.Package?.Folder), one != null));
        m.Items.Add(Mi(sel.Count > 1 ? "Copy links" : "Copy link", "", () => CopyText(string.Join("\r\n", sel.Select(i => i.Url)))));
        m.Items.Add(Mi("Rename…", "", () => Rename(one!), one != null && !one.IsActive));
        m.Items.Add(Mi("Checksum…", "", () => SetChecksum(one!), one != null));
        m.Items.Add(Mi("Move to another package…", "", () => MoveToPackage(sel)));
        m.Items.Add(Mi("Open link in browser", "", () => Shell.OpenUrl(one!.Url), one != null));
        m.Items.Add(Mi("Set speed limit for this link…", "", () => SetItemLimit(sel)));
        m.Items.Add(new Separator());
        m.Items.Add(Mi("Reset (download again)", "", () => ResetItems(sel)));
        m.Items.Add(Mi("Remove from list", "", () => RemoveItems(sel, false)));
        m.Items.Add(Mi("Delete files from disk…", "", () => RemoveItems(sel, true)));
        return m;
    }

    private ContextMenu BuildPackageMenu(DownloadPackage pkg)
    {
        List<DownloadItem> items; lock (pkg.Items) items = pkg.Items.ToList();
        bool anyActive = items.Any(i => i.IsActive);
        bool hasArchives = items.Any(i => i.State == DownloadState.Finished && !string.IsNullOrEmpty(i.TargetPath) && Extractor.IsArchive(i.TargetPath!));
        var m = new ContextMenu();
        m.Items.Add(Mi("Start package", "", () => Manager.StartItems(items), items.Any(i => i.State != DownloadState.Finished)));
        m.Items.Add(Mi("Stop package", "", () => Manager.StopItems(items), anyActive || items.Any(i => i.State is DownloadState.Queued or DownloadState.Waiting)));
        m.Items.Add(new Separator());
        m.Items.Add(Mi("Rename package…", "", () =>
        {
            var n = Dialogs.Input(Window.GetWindow(this), "Rename package", "New package name", pkg.Name);
            if (!string.IsNullOrWhiteSpace(n)) pkg.Name = n.Trim();
        }));
        m.Items.Add(Mi("Change download folder…", "", () =>
        {
            var f = Dialogs.PickFolder(Window.GetWindow(this), pkg.Folder, "Download folder for this package");
            if (f != null) { pkg.Folder = f; VM.Toast("New files of this package will be saved to " + f); }
        }));
        m.Items.Add(Mi("Archive passwords…", "", () =>
        {
            var t = Dialogs.Input(Window.GetWindow(this), "Archive passwords", "One password per line", string.Join("\n", pkg.Passwords), true);
            if (t != null) pkg.Passwords = t.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).Select(x => x.Trim()).Where(x => x.Length > 0).ToList();
        }));
        m.Items.Add(Mi("Extract archives after download", "", () => pkg.ExtractAfter = !pkg.ExtractAfter, true, true, pkg.ExtractAfter));
        m.Items.Add(Mi("Extract now", "", async () => { pkg.Extracted = false; await Manager.ExtractPackageAsync(pkg); }, hasArchives));
        m.Items.Add(new Separator());
        var prio = new List<object>();
        foreach (var p in new[] { LinkPriority.Highest, LinkPriority.High, LinkPriority.Normal, LinkPriority.Low, LinkPriority.Lowest })
        {
            var pp = p;
            prio.Add(Mi(PriorityLabel(p), null, () => Manager.SetPriority(items, pp), true, true, items.All(i => i.Priority == p)));
        }
        m.Items.Add(Sub("Priority", "", prio.ToArray()));
        m.Items.Add(Sub("Move package", "",
            Mi("To top", "", () => Manager.List.MovePackages(new[] { pkg }, MoveDirection.Top)),
            Mi("Up", "", () => Manager.List.MovePackages(new[] { pkg }, MoveDirection.Up)),
            Mi("Down", "", () => Manager.List.MovePackages(new[] { pkg }, MoveDirection.Down)),
            Mi("To bottom", "", () => Manager.List.MovePackages(new[] { pkg }, MoveDirection.Bottom))));
        m.Items.Add(Mi("Open folder", "", () => Shell.OpenFolder(pkg.Folder)));
        m.Items.Add(Mi("Copy all links", "", () => CopyText(string.Join("\r\n", items.Select(i => i.Url)))));
        m.Items.Add(new Separator());
        m.Items.Add(Mi("Reset package", "", () => ResetItems(items)));
        m.Items.Add(Mi("Remove package from list", "", () => RemoveItems(items, false)));
        m.Items.Add(Mi("Delete package files…", "", () => RemoveItems(items, true)));
        return m;
    }

    // ---------------------------------------------------------------- actions

    private void Reorder(List<DownloadItem> sel, MoveDirection dir)
    {
        Manager.List.MoveItems(sel, dir);
        // the grid is rebuilt (Reset) after a structural change – restore the selection afterwards
        void Restore()
        {
            Manager.List.Changed -= Restore;
            Dispatcher.BeginInvoke(new Action(() =>
            {
                ItemsGrid.SelectedItems.Clear();
                foreach (var i in sel) ItemsGrid.SelectedItems.Add(i);
            }), System.Windows.Threading.DispatcherPriority.Loaded);
        }
        Manager.List.Changed += Restore;
    }

    private void Rename(DownloadItem item)
    {
        var n = Dialogs.Input(Window.GetWindow(this), "Rename file", "New file name", item.DisplayName);
        if (string.IsNullOrWhiteSpace(n)) return;
        if (!Manager.Rename(item, n, out var err)) Dialogs.Error(Window.GetWindow(this), "Could not rename", err ?? "Unknown error");
    }

    private static string MagnetOf(DownloadItem i)
        => TorrentLinks.IsMagnet(i.Url) ? i.Url : "magnet:?xt=urn:btih:" + i.InfoHash + "&dn=" + Uri.EscapeDataString(i.DisplayName);

    private async void ChooseTorrentFiles(DownloadItem item)
    {
        var owner = Window.GetWindow(this);
        if (string.IsNullOrEmpty(item.TorrentFilePath) || !File.Exists(item.TorrentFilePath))
        {
            Dialogs.Info(owner, "The file list is not known yet", "Fetchly learns the files of a magnet link from its peers. Start the torrent, wait until it shows its name and size, then try again.");
            return;
        }
        List<TorrentFileEntry> files;
        try { files = await TorrentLinks.ListFilesAsync(item.TorrentFilePath!); }
        catch (Exception ex) { Dialogs.Error(owner, "Could not read the torrent", ex.Message); return; }
        var dlg = new TorrentFilesWindow(item, files) { Owner = owner };
        if (dlg.ShowDialog() != true) return;
        var skip = item.TorrentSkippedFiles.ToHashSet();
        item.TotalSize = files.Where(f => !skip.Contains(f.Index)).Sum(f => f.Length);
        await Manager.ApplyTorrentFilesAsync(item);
    }

    private void EditSeedRules(List<DownloadItem> torrents)
    {
        var dlg = new SeedRulesWindow(torrents, VM.Settings) { Owner = Window.GetWindow(this) };
        if (dlg.ShowDialog() != true) return;
        var toSeed = torrents.Where(i => i.State == DownloadState.Finished && !Manager.IsItemRunning(i)
                                         && TorrentSeedPolicy.Resolve(VM.Settings, i).Mode != SeedMode.Never).ToList();
        if (toSeed.Count > 0) Manager.StartSeeding(toSeed);
    }

    private async void SetChecksum(DownloadItem item)
    {
        var t = Dialogs.Input(Window.GetWindow(this), "Checksum", "Expected checksum, for example sha256:… or md5:… (leave empty to remove). It is verified when the download finishes.", item.ExpectedHash ?? "");
        if (t == null) return;
        t = t.Trim();
        if (t.Length == 0) { item.ExpectedHash = null; return; }
        if (!HashVerifier.TryParse(t, out var algo, out var hex)) { Dialogs.Error(Window.GetWindow(this), "Not a valid checksum", "Use md5:…, sha1:…, sha256:…, sha512:… or crc32:… followed by the hex value."); return; }
        item.ExpectedHash = algo + ":" + hex;
        if (item.State == DownloadState.Finished && !string.IsNullOrEmpty(item.TargetPath) && File.Exists(item.TargetPath))
        {
            VM.Toast("Verifying checksum…");
            try
            {
                var (ok, actual) = await HashVerifier.VerifyAsync(item.TargetPath!, item.ExpectedHash, System.Threading.CancellationToken.None);
                VM.Toast(ok ? "Checksum matches" : $"Checksum does NOT match (file has {actual})", !ok);
            }
            catch (Exception ex) { VM.Toast("Could not verify: " + ex.Message, true); }
        }
    }

    private void MoveToPackage(List<DownloadItem> sel)
    {
        var name = Dialogs.Input(Window.GetWindow(this), "Move to package", "Name of the target package (created if it does not exist)", sel[0].Package?.Name ?? "");
        if (string.IsNullOrWhiteSpace(name)) return;
        name = name.Trim();
        var list = Manager.List;
        var target = list.FindPackage(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (target == null)
        {
            var src = sel[0].Package!;
            target = new DownloadPackage
            {
                Name = name, AutoKey = "name:" + name, ExtractAfter = src.ExtractAfter,
                Folder = VM.Settings.SubfolderPerPackage ? Path.Combine(VM.Settings.DownloadFolder, FileNameUtil.SanitizeFolderName(name)) : VM.Settings.DownloadFolder
            };
        }
        list.MoveItemsToPackage(sel, target);
    }

    private void SetItemLimit(List<DownloadItem> sel)
    {
        var cur = sel[0].SpeedLimit > 0 ? (sel[0].SpeedLimit / 1024).ToString() : "0";
        var t = Dialogs.Input(Window.GetWindow(this), "Speed limit for this link", "Maximum speed in KB/s (0 = no individual limit). Applies the next time the download starts.", cur);
        if (t == null) return;
        if (!long.TryParse(t.Trim(), out var kb) || kb < 0) { Dialogs.Error(Window.GetWindow(this), "Invalid value", "Please enter a whole number of KB/s."); return; }
        foreach (var i in sel) i.SpeedLimit = kb * 1024;
    }

    private async void ResetItems(List<DownloadItem> items)
    {
        bool hasData = items.Any(i => i.Downloaded > 0 || i.State == DownloadState.Finished);
        if (hasData && !Dialogs.Confirm(Window.GetWindow(this), "Download again?",
                $"{items.Count} link(s) will be reset and downloaded from the beginning. Existing partial or finished files will be deleted.", "Reset", "Cancel", true)) return;
        await Manager.ResetItemsAsync(items);
    }

    private async void RemoveItems(List<DownloadItem> items, bool deleteFiles)
    {
        if (deleteFiles)
        {
            if (!Dialogs.Confirm(Window.GetWindow(this), "Delete files from disk?",
                    $"{items.Count} link(s) will be removed and their files deleted from disk. This cannot be undone.", "Delete", "Cancel", true)) return;
        }
        else if (items.Count > 5 && !Dialogs.Confirm(Window.GetWindow(this), "Remove from list?",
                     $"Remove {items.Count} links from the list? Finished files stay on disk; unfinished partial data is discarded.", "Remove", "Cancel", true)) return;
        await Manager.RemoveItemsAsync(items, deleteFiles);
    }
}
