using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using Fetchly.App.Services;
using Fetchly.Core;

namespace Fetchly.App.Views;

public sealed class TorrentFileRow : ObservableObject
{
    private bool _selected = true;
    public int Index { get; init; }
    public string Path { get; init; } = "";
    public long Length { get; init; }
    public string SizeText => Fmt.Bytes(Length);
    public bool Selected { get => _selected; set => Set(ref _selected, value); }
}

public partial class TorrentFilesWindow : Window
{
    private readonly DownloadItem _item;
    private readonly ObservableCollection<TorrentFileRow> _rows = new();

    public TorrentFilesWindow(DownloadItem item, List<TorrentFileEntry> files)
    {
        InitializeComponent();
        WindowEffects.Hook(this);
        _item = item;
        TitleText.Text = item.DisplayName;
        var skip = item.TorrentSkippedFiles.ToHashSet();
        foreach (var f in files)
        {
            var row = new TorrentFileRow { Index = f.Index, Path = f.Path, Length = f.Length, Selected = !skip.Contains(f.Index) };
            row.PropertyChanged += (_, _) => UpdateSummary();
            _rows.Add(row);
        }
        FilesList.ItemsSource = _rows;
        UpdateSummary();
    }

    private void UpdateSummary()
    {
        long sel = _rows.Where(r => r.Selected).Sum(r => r.Length);
        SummaryText.Text = $"{_rows.Count(r => r.Selected)} of {_rows.Count} files selected · {Fmt.Bytes(sel)} of {Fmt.Bytes(_rows.Sum(r => r.Length))}";
    }

    private void All_Click(object sender, RoutedEventArgs e) { foreach (var r in _rows) r.Selected = true; }
    private void None_Click(object sender, RoutedEventArgs e) { foreach (var r in _rows) r.Selected = false; }

    private void Apply_Click(object sender, RoutedEventArgs e)
    {
        if (!_rows.Any(r => r.Selected)) { Dialogs.Error(this, "Nothing selected", "Select at least one file to download."); return; }
        _item.TorrentSkippedFiles = _rows.Where(r => !r.Selected).Select(r => r.Index).ToList();
        DialogResult = true;
    }
}

public partial class SeedRulesWindow : Window
{
    private readonly List<DownloadItem> _items;
    private readonly AppSettings _s;
    private static readonly SeedMode[] Modes = { SeedMode.Never, SeedMode.Ratio, SeedMode.Time, SeedMode.RatioOrTime, SeedMode.RatioAndTime, SeedMode.Forever };

    public SeedRulesWindow(List<DownloadItem> items, AppSettings settings)
    {
        InitializeComponent();
        WindowEffects.Hook(this);
        _items = items; _s = settings;
        SubText.Text = items.Count == 1 ? items[0].DisplayName : $"{items.Count} torrents";
        var def = new SeedGoal(settings.TorrentSeedMode, settings.TorrentSeedRatio, settings.TorrentSeedMinutes);
        DefaultItem.Content = "Use the default (" + def + ")";
        var first = items[0];
        ModeBox.SelectedIndex = first.SeedModeOverride is { } m ? Array.IndexOf(Modes, m) + 1 : 0;
        RatioBox.Text = (first.SeedRatioOverride ?? settings.TorrentSeedRatio).ToString("0.##", CultureInfo.InvariantCulture);
        MinutesBox.Text = (first.SeedMinutesOverride ?? settings.TorrentSeedMinutes).ToString("0.##", CultureInfo.InvariantCulture);
        Mode_Changed(this, null!);
    }

    private SeedMode? Selected => ModeBox.SelectedIndex <= 0 ? null : Modes[ModeBox.SelectedIndex - 1];

    private void Mode_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (RatioPanel == null) return;
        var m = Selected;
        RatioPanel.Visibility = m is SeedMode.Ratio or SeedMode.RatioOrTime or SeedMode.RatioAndTime ? Visibility.Visible : Visibility.Collapsed;
        TimePanel.Visibility = m is SeedMode.Time or SeedMode.RatioOrTime or SeedMode.RatioAndTime ? Visibility.Visible : Visibility.Collapsed;
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        var mode = Selected;
        double ratio = 0, minutes = 0;
        if (RatioPanel.Visibility == Visibility.Visible &&
            (!double.TryParse(RatioBox.Text.Trim().Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out ratio) || ratio < 0))
        { Dialogs.Error(this, "Invalid ratio", "Enter a number such as 1.0 or 2.5."); return; }
        if (TimePanel.Visibility == Visibility.Visible &&
            (!double.TryParse(MinutesBox.Text.Trim().Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out minutes) || minutes <= 0))
        { Dialogs.Error(this, "Invalid time", "Enter the number of minutes, for example 120."); return; }
        foreach (var i in _items)
        {
            i.SeedModeOverride = mode;
            i.SeedRatioOverride = mode != null && RatioPanel.Visibility == Visibility.Visible ? ratio : null;
            i.SeedMinutesOverride = mode != null && TimePanel.Visibility == Visibility.Visible ? minutes : null;
            if (mode != null) i.SeedingComplete = false;          // a new goal deserves a new chance to seed
        }
        DialogResult = true;
    }
}
