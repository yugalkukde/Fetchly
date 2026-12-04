using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using Fetchly.Core;

namespace Fetchly.App.Views;

public static class UiHelpers
{
    public static T? FindAncestor<T>(DependencyObject? d) where T : DependencyObject
    {
        while (d != null)
        {
            if (d is T t) return t;
            d = d is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d);
        }
        return null;
    }

    public static DownloadPackage? PackageAt(DependencyObject? d)
    {
        var gi = FindAncestor<GroupItem>(d);
        return (gi?.DataContext as CollectionViewGroup)?.Name as DownloadPackage;
    }

    public static MenuItem Mi(string header, string? glyph, Action? click, bool enabled = true, bool check = false, bool isChecked = false)
    {
        var m = new MenuItem { Header = header, IsEnabled = enabled, IsCheckable = check, IsChecked = isChecked };
        if (glyph != null) m.Icon = new TextBlock { Text = glyph, FontFamily = (FontFamily)Application.Current.FindResource("IconFont"), FontSize = 14 };
        if (click != null) m.Click += (_, _) => click();
        return m;
    }

    public static MenuItem Sub(string header, string? glyph, params object[] items)
    {
        var m = Mi(header, glyph, null);
        foreach (var i in items) m.Items.Add(i);
        return m;
    }

    public static List<DownloadItem> Selected(DataGrid grid) => grid.SelectedItems.OfType<DownloadItem>().ToList();

    public static void SelectRowUnderMouse(DataGrid grid, MouseButtonEventArgs e)
    {
        var row = FindAncestor<DataGridRow>(e.OriginalSource as DependencyObject);
        if (row == null) return;
        if (!row.IsSelected)
        {
            grid.SelectedItems.Clear();
            row.IsSelected = true;
        }
    }

    public static void CopyText(string text)
    {
        Services.ClipboardMonitor.IgnoreUntilUtc = DateTime.UtcNow.AddSeconds(2);
        try { Clipboard.SetText(text); } catch { }
    }

    public static string PriorityLabel(LinkPriority p) => p switch
    {
        LinkPriority.Highest => "Highest", LinkPriority.High => "High", LinkPriority.Normal => "Normal", LinkPriority.Low => "Low", _ => "Lowest"
    };
}
