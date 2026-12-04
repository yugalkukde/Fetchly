using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using Fetchly.App.Services;
using Fetchly.Core;
using static Fetchly.App.Views.UiHelpers;

namespace Fetchly.App.Views;

public partial class GrabberView : UserControl
{
    private MainViewModel VM => (MainViewModel)DataContext;
    private LinkGrabber Grabber => VM.Grabber;

    public GrabberView()
    {
        InitializeComponent();
        Loaded += (_, _) =>
        {
            VM.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(MainViewModel.GrabberCount)) UpdateEmpty();
            };
            UpdateEmpty();
        };
    }

    private void UpdateEmpty() => EmptyState.Visibility = VM.GrabberCount == 0 ? Visibility.Visible : Visibility.Collapsed;

    // ---------------------------------------------------------------- toolbar

    private void Add_Click(object sender, RoutedEventArgs e) => VM.ShowAddLinks?.Invoke(null);

    private void ConfirmAll_Click(object sender, RoutedEventArgs e)
    {
        var items = Grabber.List.SnapshotItems().Where(i => i.Availability != Availability.Offline && i.Availability != Availability.Checking).ToList();
        int skipped = Grabber.List.ItemCount - items.Count;
        if (items.Count == 0) { VM.Toast(skipped > 0 ? "Only offline or still-checking links are left" : "Nothing to add", true); return; }
        Confirm(items);
    }

    private void ConfirmSelected_Click(object sender, RoutedEventArgs e)
    {
        var sel = Selected(ItemsGrid);
        if (sel.Count == 0) { VM.Toast("Select some links first"); return; }
        Confirm(sel);
    }

    private void Confirm(List<DownloadItem> items, bool? start = null)
    {
        bool go = start ?? VM.Settings.AutoStartDownloads;
        int n = Grabber.ConfirmItems(items, go);
        VM.Toast(go ? $"Added {n} link(s) and started downloading" : $"Added {n} link(s) to downloads");
    }

    private async void Recheck_Click(object sender, RoutedEventArgs e)
    {
        var sel = Selected(ItemsGrid);
        var items = sel.Count > 0 ? sel : Grabber.List.SnapshotItems().ToList();
        await Grabber.RecheckAsync(items);
    }

    private void RemoveOffline_Click(object sender, RoutedEventArgs e) => Grabber.RemoveOffline();

    private void ClearAll_Click(object sender, RoutedEventArgs e)
    {
        if (Grabber.List.ItemCount == 0) return;
        if (Dialogs.Confirm(Window.GetWindow(this), "Clear the Link Grabber?", $"Remove all {Grabber.List.ItemCount} links?", "Clear", "Cancel", true)) Grabber.Clear();
    }

    private void CancelChecks_Click(object sender, RoutedEventArgs e) => Grabber.CancelAll();

    // ---------------------------------------------------------------- grid events

    private void Grid_PreviewRightDown(object sender, MouseButtonEventArgs e) => SelectRowUnderMouse(ItemsGrid, e);

    private void Grid_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        var row = FindAncestor<DataGridRow>(e.OriginalSource as DependencyObject);
        if (row?.Item is DownloadItem i && i.Availability != Availability.Offline) Confirm(new List<DownloadItem> { i });
    }

    private void Grid_KeyDown(object sender, KeyEventArgs e)
    {
        var sel = Selected(ItemsGrid);
        if (sel.Count == 0) return;
        if (e.Key == Key.Delete) { Grabber.RemoveItems(sel); e.Handled = true; }
        else if (e.Key == Key.Enter) { Confirm(sel); e.Handled = true; }
    }

    private void Grid_ButtonClick(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is not Button { Tag: DownloadPackage pkg } b) return;
        e.Handled = true;
        if (b.Content is string) { List<DownloadItem> items; lock (pkg.Items) items = pkg.Items.Where(i => i.Availability != Availability.Offline).ToList(); Confirm(items); }
        else
        {
            var menu = BuildPackageMenu(pkg);
            menu.PlacementTarget = b;
            menu.Placement = PlacementMode.Bottom;
            menu.IsOpen = true;
        }
    }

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

    // ---------------------------------------------------------------- menus

    private ContextMenu BuildItemMenu(List<DownloadItem> sel)
    {
        var one = sel.Count == 1 ? sel[0] : null;
        var m = new ContextMenu();
        m.Items.Add(Mi("Add to downloads", "", () => Confirm(sel, false)));
        m.Items.Add(Mi("Add to downloads and start", "", () => Confirm(sel, true)));
        m.Items.Add(new Separator());
        var prio = new List<object>();
        foreach (var p in new[] { LinkPriority.Highest, LinkPriority.High, LinkPriority.Normal, LinkPriority.Low, LinkPriority.Lowest })
        {
            var pp = p;
            prio.Add(Mi(PriorityLabel(p), null, () => { foreach (var i in sel) i.Priority = pp; }, true, true, sel.All(i => i.Priority == p)));
        }
        m.Items.Add(Sub("Priority", "", prio.ToArray()));
        m.Items.Add(Mi("Move to another package…", "", () => MoveToPackage(sel)));
        m.Items.Add(Mi("Rename file…", "", () =>
        {
            var n = Dialogs.Input(Window.GetWindow(this), "Rename file", "New file name", one!.DisplayName);
            if (!string.IsNullOrWhiteSpace(n)) one.FileName = FileNameUtil.Sanitize(n);
        }, one != null));
        m.Items.Add(new Separator());
        m.Items.Add(Mi("Open link in browser", "", () => Shell.OpenUrl(one!.Url), one != null));
        m.Items.Add(Mi(sel.Count > 1 ? "Copy links" : "Copy link", "", () => CopyText(string.Join("\r\n", sel.Select(i => i.Url)))));
        m.Items.Add(Mi("Recheck", "", async () => await Grabber.RecheckAsync(sel)));
        m.Items.Add(new Separator());
        m.Items.Add(Mi("Remove", "", () => Grabber.RemoveItems(sel)));
        return m;
    }

    private ContextMenu BuildPackageMenu(DownloadPackage pkg)
    {
        List<DownloadItem> items; lock (pkg.Items) items = pkg.Items.ToList();
        var m = new ContextMenu();
        m.Items.Add(Mi("Add package to downloads", "", () => Confirm(items.Where(i => i.Availability != Availability.Offline).ToList(), false)));
        m.Items.Add(Mi("Add package and start", "", () => Confirm(items.Where(i => i.Availability != Availability.Offline).ToList(), true)));
        m.Items.Add(new Separator());
        m.Items.Add(Mi("Rename package…", "", () =>
        {
            var n = Dialogs.Input(Window.GetWindow(this), "Rename package", "New package name", pkg.Name);
            if (!string.IsNullOrWhiteSpace(n)) pkg.Name = n.Trim();
        }));
        m.Items.Add(Mi("Change download folder…", "", () =>
        {
            var f = Dialogs.PickFolder(Window.GetWindow(this), pkg.Folder, "Download folder for this package");
            if (f != null) pkg.Folder = f;
        }));
        m.Items.Add(Mi("Archive passwords…", "", () =>
        {
            var t = Dialogs.Input(Window.GetWindow(this), "Archive passwords", "One password per line", string.Join("\n", pkg.Passwords), true);
            if (t != null) pkg.Passwords = t.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).Select(x => x.Trim()).Where(x => x.Length > 0).ToList();
        }));
        m.Items.Add(Mi("Extract archives after download", "", () => pkg.ExtractAfter = !pkg.ExtractAfter, true, true, pkg.ExtractAfter));
        m.Items.Add(Mi("Recheck package", "", async () => await Grabber.RecheckAsync(items)));
        m.Items.Add(Mi("Copy all links", "", () => CopyText(string.Join("\r\n", items.Select(i => i.Url)))));
        m.Items.Add(new Separator());
        m.Items.Add(Mi("Remove package", "", () => Grabber.RemoveItems(items)));
        return m;
    }

    private void MoveToPackage(List<DownloadItem> sel)
    {
        var name = Dialogs.Input(Window.GetWindow(this), "Move to package", "Name of the target package (it will be created if it does not exist)", sel[0].Package?.Name ?? "");
        if (string.IsNullOrWhiteSpace(name)) return;
        name = name.Trim();
        var list = Grabber.List;
        var target = list.FindPackage(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (target == null)
        {
            var src = sel[0].Package!;
            target = new DownloadPackage
            {
                Name = name, AutoKey = "name:" + name, ExtractAfter = src.ExtractAfter,
                Folder = VM.Settings.SubfolderPerPackage ? System.IO.Path.Combine(VM.Settings.DownloadFolder, FileNameUtil.SanitizeFolderName(name)) : VM.Settings.DownloadFolder
            };
        }
        list.MoveItemsToPackage(sel, target);
    }
}
