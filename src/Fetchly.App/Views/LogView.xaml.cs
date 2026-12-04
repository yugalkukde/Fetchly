using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using Fetchly.App.Services;
using Fetchly.Core;

namespace Fetchly.App.Views;

public sealed class LogRow
{
    public LogLevel Level { get; init; }
    public string Text { get; init; } = "";
}

public partial class LogView : UserControl
{
    private readonly ObservableCollection<LogRow> _rows = new();
    private LogLevel _min = LogLevel.Info;

    public LogView()
    {
        InitializeComponent();
        LogList.ItemsSource = _rows;
        Loaded += (_, _) =>
        {
            Reload();
            Log.EntryAdded += OnEntry;
        };
        Unloaded += (_, _) => Log.EntryAdded -= OnEntry;
    }

    private void OnEntry(LogEntry e)
    {
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (e.Level < _min) return;
            _rows.Add(new LogRow { Level = e.Level, Text = e.ToString() });
            while (_rows.Count > 2000) _rows.RemoveAt(0);
            if (IsVisible && LogList.Items.Count > 0) LogList.ScrollIntoView(LogList.Items[^1]);
        }));
    }

    private void Reload()
    {
        _rows.Clear();
        foreach (var e in Log.Snapshot().Where(x => x.Level >= _min).TakeLast(2000))
            _rows.Add(new LogRow { Level = e.Level, Text = e.ToString() });
        if (LogList.Items.Count > 0) LogList.ScrollIntoView(LogList.Items[^1]);
    }

    private void Level_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded) return;
        _min = LevelBox.SelectedIndex switch { 0 => LogLevel.Debug, 1 => LogLevel.Info, 2 => LogLevel.Warn, _ => LogLevel.Error };
        Reload();
    }

    private void Copy_Click(object sender, RoutedEventArgs e) => UiHelpers.CopyText(string.Join(Environment.NewLine, _rows.Select(r => r.Text)));
    private void OpenFolder_Click(object sender, RoutedEventArgs e) => Shell.OpenFolder(AppPaths.LogDir);
    private void Clear_Click(object sender, RoutedEventArgs e) { Log.Clear(); _rows.Clear(); }
}
