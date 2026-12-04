using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Fetchly.App.Services;
using Fetchly.Core;

namespace Fetchly.App.Views;

public partial class AddLinksWindow : Window
{
    private readonly AppSettings _s;
    private readonly List<string> _torrentFiles = new();
    public AddLinksRequest? Result { get; private set; }

    public AddLinksWindow(AppSettings settings, string? initialText)
    {
        InitializeComponent();
        WindowEffects.Hook(this);
        _s = settings;
        DirectBox.IsChecked = _s.AutoConfirmLinks;
        StartBox.IsChecked = _s.AutoStartDownloads;
        ExtractBox.IsChecked = _s.AutoExtract;
        DeepBox.IsChecked = _s.DeepAnalyseHtml;
        FolderHint.Text = $"Default: {_s.DownloadFolder}" + (_s.SubfolderPerPackage ? "  (one sub-folder per package)" : "");
        if (!string.IsNullOrWhiteSpace(initialText)) LinksBox.Text = initialText;
        else
        {
            try
            {
                if (Clipboard.ContainsText())
                {
                    var urls = LinkParser.ExtractUrls(Clipboard.GetText());
                    if (urls.Count > 0) LinksBox.Text = string.Join(Environment.NewLine, urls);
                }
            }
            catch { }
        }
        MaxHeight = SystemParameters.WorkArea.Height - 24;
        Loaded += (_, _) => { LinksBox.Focus(); LinksBox.CaretIndex = LinksBox.Text.Length; UpdateCount(); };
        PreviewKeyDown += (_, e) => { if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.Control) { Add_Click(this, new RoutedEventArgs()); e.Handled = true; } };
    }

    private void UpdateCount()
    {
        Placeholder.Visibility = string.IsNullOrEmpty(LinksBox.Text) ? Visibility.Visible : Visibility.Collapsed;
        int n = LinkParser.ExtractUrls(LinksBox.Text).Count;
        int t = _torrentFiles.Count;
        var parts = new List<string>();
        if (n > 0) parts.Add(n == 1 ? "1 link detected" : $"{n} links detected");
        if (t > 0) parts.Add(t == 1 ? "1 torrent file attached" : $"{t} torrent files attached");
        CountText.Text = parts.Count == 0 ? "No links detected yet" : string.Join(" · ", parts);
        AddBtn.IsEnabled = n + t > 0;
    }

    private void LinksBox_TextChanged(object sender, TextChangedEventArgs e) => UpdateCount();

    private void Paste_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (!Clipboard.ContainsText()) return;
            var t = Clipboard.GetText();
            LinksBox.Text = string.IsNullOrWhiteSpace(LinksBox.Text) ? t : LinksBox.Text.TrimEnd() + Environment.NewLine + t;
        }
        catch { }
    }

    private void Import_Click(object sender, RoutedEventArgs e)
    {
        var files = Dialogs.PickFiles(this, "Link files|*.torrent;*.txt;*.crawljob;|*.txt;*.crawljob;*.html;*.htm;*.metalink;*.meta4;*.url|All files|*.*", "Import links from a file");
        if (files != null) ImportFiles(files);
    }

    private void ImportFiles(string[] files)
    {
        foreach (var f in files)
        {
            try
            {
                if (f.EndsWith(".torrent", StringComparison.OrdinalIgnoreCase))
                {
                    if (!TorrentLinks.TryLoadFile(f, out _, out _)) { Dialogs.Error(this, "Not a valid torrent", Path.GetFileName(f) + " is not a valid .torrent file."); continue; }
                    if (!_torrentFiles.Contains(f, StringComparer.OrdinalIgnoreCase)) _torrentFiles.Add(f);
                    UpdateCount();
                    continue;
                }
                foreach (var r in LinkImport.FromFile(f))
                {
                    var urls = LinkParser.ExtractUrls(r.Text);
                    if (urls.Count == 0) continue;
                    LinksBox.Text = (string.IsNullOrWhiteSpace(LinksBox.Text) ? "" : LinksBox.Text.TrimEnd() + Environment.NewLine) + string.Join(Environment.NewLine, urls);
                    if (!string.IsNullOrWhiteSpace(r.PackageName) && string.IsNullOrWhiteSpace(PackageBox.Text)) PackageBox.Text = r.PackageName;
                }
            }
            catch (Exception ex) { Dialogs.Error(this, "Could not import " + Path.GetFileName(f), ex.Message); }
        }
    }

    private void LinksBox_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) || e.Data.GetDataPresent(DataFormats.UnicodeText) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void LinksBox_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop) && e.Data.GetData(DataFormats.FileDrop) is string[] files) ImportFiles(files.Where(LinkImport.IsImportable).ToArray());
        else if (e.Data.GetDataPresent(DataFormats.UnicodeText))
            LinksBox.Text = (string.IsNullOrWhiteSpace(LinksBox.Text) ? "" : LinksBox.Text.TrimEnd() + Environment.NewLine) + (string)e.Data.GetData(DataFormats.UnicodeText);
        e.Handled = true;
    }

    private void Browse_Click(object sender, RoutedEventArgs e)
    {
        var f = Dialogs.PickFolder(this, FolderBox.Text, "Save downloads to");
        if (f != null) FolderBox.Text = f;
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) { DialogResult = false; }

    private void Add_Click(object sender, RoutedEventArgs e)
    {
        var folder = FolderBox.Text.Trim();
        if (folder.Length > 0)
        {
            try { folder = Path.GetFullPath(folder); }
            catch { Dialogs.Error(this, "Invalid folder", "The folder path is not valid."); return; }
        }
        bool direct = DirectBox.IsChecked == true;
        Result = new AddLinksRequest
        {
            Text = LinksBox.Text,
            PackageName = NullIfEmpty(PackageBox.Text),
            Folder = folder.Length > 0 ? folder : null,
            Priority = PriorityBox.SelectedIndex switch { 0 => LinkPriority.Highest, 1 => LinkPriority.High, 3 => LinkPriority.Low, 4 => LinkPriority.Lowest, _ => LinkPriority.Normal },
            Password = NullIfEmpty(PasswordBox.Text),
            AutoConfirm = direct,
            AutoStart = direct && StartBox.IsChecked == true,
            Extract = ExtractBox.IsChecked == true,
            DeepAnalyse = DeepBox.IsChecked == true,
            Referer = NullIfEmpty(RefererBox.Text),
            Cookies = NullIfEmpty(CookieBox.Text),
            Comment = NullIfEmpty(CommentBox.Text),
            TorrentFiles = _torrentFiles.ToList(),
            Source = "Add dialog"
        };
        // remember the choices for next time
        _s.AutoConfirmLinks = direct;
        _s.AutoStartDownloads = StartBox.IsChecked == true;
        _s.DeepAnalyseHtml = DeepBox.IsChecked == true;
        DialogResult = true;
    }

    private static string? NullIfEmpty(string s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
}
