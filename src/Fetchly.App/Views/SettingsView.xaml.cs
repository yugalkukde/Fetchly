using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Fetchly.App.Services;
using Fetchly.Core;

namespace Fetchly.App.Views;

public partial class SettingsView : UserControl
{
    private MainViewModel VM => (MainViewModel)DataContext;
    private AppSettings S => VM.Settings;
    private readonly ObservableCollection<LinkFilterRule> _filters = new();
    private readonly ObservableCollection<PackagizerRule> _packagizer = new();
    private readonly ObservableCollection<ScheduleRule> _schedules = new();
    private readonly ObservableCollection<string> _watch = new();
    private bool _loaded;

    public SettingsView()
    {
        InitializeComponent();
        Loaded += OnLoaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_loaded) { RefreshStatus(); return; }
        _loaded = true;
        foreach (var f in S.LinkFilters) _filters.Add(f);
        foreach (var p in S.Packagizer) _packagizer.Add(p);
        foreach (var s in S.Schedules) _schedules.Add(s);
        foreach (var w in S.WatchFolders) _watch.Add(w);
        FilterList.ItemsSource = _filters;
        PackagizerList.ItemsSource = _packagizer;
        ScheduleList.ItemsSource = _schedules;
        WatchList.ItemsSource = _watch;
        AccountList.ItemsSource = VM.Accounts.Accounts;
        PasswordsBox.Text = string.Join(Environment.NewLine, S.ExtractPasswords);
        TrackersBox.Text = string.Join(Environment.NewLine, S.TorrentExtraTrackers);
        PeersBox.Text = string.Join(Environment.NewLine, S.TorrentExtraPeers);
        ProxyPass.Password = S.ProxyPassword;
        var v = typeof(App).Assembly.GetName().Version;
        VersionText.Text = $"Version {v?.Major}.{v?.Minor}.{v?.Build}";
        DataPathText.Text = "Data: " + AppPaths.DataDir;
        BuildAccentSwatches();
        S.PropertyChanged += (_, a) => { if (a.PropertyName == nameof(AppSettings.AccentColor)) BuildAccentSwatches(); };
        RefreshStatus();
    }

    private void RefreshStatus()
    {
        CnlStatus.Text = "Click'n'Load: " + VM.Services.Remote.CnlStatus;
        ApiStatus.Text = "API: " + VM.Services.Remote.ApiStatus;
        TorrentStatusText.Text = "BitTorrent engine: " + VM.Manager.Torrents.Status;
    }

    private void Categories_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded && Sec0 == null) return;
        var panels = new[] { Sec0, Sec1, SecT, Sec2, Sec3, Sec4, Sec5, Sec6, Sec7, Sec8, Sec9, Sec10 };
        for (int i = 0; i < panels.Length; i++)
            if (panels[i] != null) panels[i].Visibility = i == Categories.SelectedIndex ? Visibility.Visible : Visibility.Collapsed;
        if (Categories.SelectedIndex is 2 or 9) RefreshStatus();
    }

    // ---------------------------------------------------------------- general

    private void BrowseDownloadFolder_Click(object sender, RoutedEventArgs e)
    {
        var f = Dialogs.PickFolder(Window.GetWindow(this), S.DownloadFolder, "Default download folder");
        if (f != null) S.DownloadFolder = f;
    }

    private void Peers_LostFocus(object sender, RoutedEventArgs e)
    {
        S.TorrentExtraPeers = PeersBox.Text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(t => t.Trim()).Where(t => t.Contains(':')).ToList();
        S.Touch();
    }

    private void Trackers_LostFocus(object sender, RoutedEventArgs e)
    {
        S.TorrentExtraTrackers = TrackersBox.Text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(t => t.Trim()).Where(t => Uri.TryCreate(t, UriKind.Absolute, out _)).ToList();
        S.Touch();
    }

    private void ProxyPass_LostFocus(object sender, RoutedEventArgs e) => S.ProxyPassword = ProxyPass.Password;

    private void Passwords_LostFocus(object sender, RoutedEventArgs e)
    {
        S.ExtractPasswords = PasswordsBox.Text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).Select(p => p.Trim()).Where(p => p.Length > 0).ToList();
        S.Touch();
    }

    // ---------------------------------------------------------------- accounts

    private void AddAccount_Click(object sender, RoutedEventArgs e)
    {
        var acc = new Account();
        var dlg = new AccountEditorWindow(acc) { Owner = Window.GetWindow(this) };
        if (dlg.ShowDialog() == true) { VM.Accounts.Accounts.Add(acc); VM.Accounts.Save(); }
    }

    private void EditAccount_Click(object sender, RoutedEventArgs e)
    {
        if (AccountList.SelectedItem is not Account acc) return;
        var dlg = new AccountEditorWindow(acc) { Owner = Window.GetWindow(this) };
        if (dlg.ShowDialog() == true) VM.Accounts.Save();
    }

    private void RemoveAccount_Click(object sender, RoutedEventArgs e)
    {
        if (AccountList.SelectedItem is not Account acc) return;
        if (!Dialogs.Confirm(Window.GetWindow(this), "Remove account?", $"Remove the login for {acc.HostPattern}?", "Remove", "Cancel", true)) return;
        VM.Accounts.Accounts.Remove(acc);
        VM.Accounts.Save();
    }

    private void AccountToggle_Click(object sender, RoutedEventArgs e) => VM.Accounts.Save();

    // ---------------------------------------------------------------- rules

    private static T Clone<T>(T o) => JsonSerializer.Deserialize<T>(JsonSerializer.Serialize(o))!;

    private void SyncRules()
    {
        S.LinkFilters = _filters.ToList();
        S.Packagizer = _packagizer.ToList();
        S.Schedules = _schedules.ToList();
        S.Touch();
    }

    private void RuleToggle_Click(object sender, RoutedEventArgs e) => SyncRules();

    private void AddFilter_Click(object sender, RoutedEventArgs e)
    {
        var r = new LinkFilterRule { Name = "Exclude images", Conditions = { new RuleCondition { Field = RuleField.Category, Op = RuleOp.Equals, Value = "Image" } } };
        var dlg = new RuleEditorWindow(r, false) { Owner = Window.GetWindow(this) };
        if (dlg.ShowDialog() == true) { _filters.Add(r); SyncRules(); }
    }

    private void EditFilter_Click(object sender, RoutedEventArgs e)
    {
        if (FilterList.SelectedItem is not LinkFilterRule old) return;
        var copy = Clone(old);
        var dlg = new RuleEditorWindow(copy, false) { Owner = Window.GetWindow(this) };
        if (dlg.ShowDialog() == true) { _filters[_filters.IndexOf(old)] = copy; SyncRules(); }
    }

    private void RemoveFilter_Click(object sender, RoutedEventArgs e)
    {
        if (FilterList.SelectedItem is LinkFilterRule r) { _filters.Remove(r); SyncRules(); }
    }

    private void AddPackagizer_Click(object sender, RoutedEventArgs e)
    {
        var r = new PackagizerRule { Name = "New rule", Conditions = { new RuleCondition { Field = RuleField.Extension, Op = RuleOp.Equals, Value = "mp4" } } };
        var dlg = new RuleEditorWindow(r, true) { Owner = Window.GetWindow(this) };
        if (dlg.ShowDialog() == true) { _packagizer.Add(r); SyncRules(); }
    }

    private void EditPackagizer_Click(object sender, RoutedEventArgs e)
    {
        if (PackagizerList.SelectedItem is not PackagizerRule old) return;
        var copy = Clone(old);
        var dlg = new RuleEditorWindow(copy, true) { Owner = Window.GetWindow(this) };
        if (dlg.ShowDialog() == true) { _packagizer[_packagizer.IndexOf(old)] = copy; SyncRules(); }
    }

    private void RemovePackagizer_Click(object sender, RoutedEventArgs e)
    {
        if (PackagizerList.SelectedItem is PackagizerRule r) { _packagizer.Remove(r); SyncRules(); }
    }

    // ---------------------------------------------------------------- schedules

    private void AddSchedule_Click(object sender, RoutedEventArgs e)
    {
        var r = new ScheduleRule { Name = "Night downloads" };
        var dlg = new ScheduleEditorWindow(r) { Owner = Window.GetWindow(this) };
        if (dlg.ShowDialog() == true) { _schedules.Add(r); SyncRules(); }
    }

    private void EditSchedule_Click(object sender, RoutedEventArgs e)
    {
        if (ScheduleList.SelectedItem is not ScheduleRule old) return;
        var copy = Clone(old);
        var dlg = new ScheduleEditorWindow(copy) { Owner = Window.GetWindow(this) };
        if (dlg.ShowDialog() == true) { _schedules[_schedules.IndexOf(old)] = copy; SyncRules(); }
    }

    private void RemoveSchedule_Click(object sender, RoutedEventArgs e)
    {
        if (ScheduleList.SelectedItem is ScheduleRule r) { _schedules.Remove(r); SyncRules(); }
    }

    // ---------------------------------------------------------------- integration

    private void CopyToken_Click(object sender, RoutedEventArgs e) { UiHelpers.CopyText(S.ApiToken); VM.Toast("API token copied"); }

    private void NewToken_Click(object sender, RoutedEventArgs e)
    {
        if (!Dialogs.Confirm(Window.GetWindow(this), "Create a new API token?", "Scripts using the old token will stop working.", "Create", "Cancel")) return;
        S.ApiToken = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
    }

    private void AddWatch_Click(object sender, RoutedEventArgs e)
    {
        var f = Dialogs.PickFolder(Window.GetWindow(this), null, "Folder to watch for .crawljob files");
        if (f == null || _watch.Contains(f)) return;
        _watch.Add(f);
        S.WatchFolders = _watch.ToList();
        S.WatchFoldersEnabled = true;
        S.Touch();
    }

    private void RemoveWatch_Click(object sender, RoutedEventArgs e)
    {
        if (WatchList.SelectedItem is not string f) return;
        _watch.Remove(f);
        S.WatchFolders = _watch.ToList();
        S.Touch();
    }

    // ---------------------------------------------------------------- appearance / about

    private void BuildAccentSwatches()
    {
        AccentPanel.Children.Clear();
        foreach (var (name, hex) in ThemeManager.Accents)
        {
            var color = (Color)ColorConverter.ConvertFromString(hex);
            bool selected = string.Equals(S.AccentColor, hex, StringComparison.OrdinalIgnoreCase);
            var b = new Button
            {
                Width = 28, Height = 28, Margin = new Thickness(0, 0, 8, 6), ToolTip = name, Padding = new Thickness(0),
                Background = new SolidColorBrush(color),
                BorderBrush = selected ? (Brush)FindResource("TextBrush") : Brushes.Transparent,
                BorderThickness = new Thickness(2),
                Template = (ControlTemplate)XamlReaderParse(),
                Tag = hex
            };
            b.Click += (_, _) => S.AccentColor = hex;
            AccentPanel.Children.Add(b);
        }
    }

    private static object XamlReaderParse() => System.Windows.Markup.XamlReader.Parse(
        "<ControlTemplate xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml' TargetType='Button'>" +
        "<Border Background='{TemplateBinding Background}' BorderBrush='{TemplateBinding BorderBrush}' BorderThickness='{TemplateBinding BorderThickness}' CornerRadius='14' Cursor='Hand'/>" +
        "</ControlTemplate>");

    private void OpenData_Click(object sender, RoutedEventArgs e) => Shell.OpenFolder(AppPaths.DataDir);
    private void OpenLogs_Click(object sender, RoutedEventArgs e) => Shell.OpenFolder(AppPaths.LogDir);
}
