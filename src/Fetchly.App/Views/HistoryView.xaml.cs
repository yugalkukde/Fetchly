using System.Collections.Specialized;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using Fetchly.App.Services;
using Fetchly.Core;

namespace Fetchly.App.Views;

public partial class HistoryView : UserControl
{
    private MainViewModel VM => (MainViewModel)DataContext;

    public HistoryView()
    {
        InitializeComponent();
        Loaded += (_, _) =>
        {
            VM.Manager.History.Entries.CollectionChanged += (_, _) => UpdateEmpty();
            UpdateEmpty();
        };
    }

    private void UpdateEmpty() => EmptyText.Visibility = VM.Manager.History.Entries.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

    private HistoryEntry? One => HistoryGrid.SelectedItems.OfType<HistoryEntry>().FirstOrDefault();

    private void Open_Click(object sender, RoutedEventArgs e)
    {
        if (One is { } h)
        {
            if (System.IO.File.Exists(h.Path)) Shell.OpenFile(h.Path);
            else VM.Toast("That file no longer exists on disk", true);
        }
    }

    private void Folder_Click(object sender, RoutedEventArgs e) { if (One is { } h) Shell.OpenFolder(h.Path); }

    private void Again_Click(object sender, RoutedEventArgs e)
    {
        var urls = HistoryGrid.SelectedItems.OfType<HistoryEntry>().Select(h => h.Url).Where(u => !string.IsNullOrEmpty(u)).ToList();
        if (urls.Count == 0) return;
        VM.AddLinks(new AddLinksRequest { Urls = urls });
    }

    private void RemoveEntries_Click(object sender, RoutedEventArgs e)
        => VM.Manager.History.Remove(HistoryGrid.SelectedItems.OfType<HistoryEntry>().ToList());

    private void Clear_Click(object sender, RoutedEventArgs e)
    {
        if (Dialogs.Confirm(Window.GetWindow(this), "Clear history?", "The list of finished downloads will be emptied. Files on disk are not touched.", "Clear", "Cancel", true))
            VM.Manager.History.Clear();
    }
}
