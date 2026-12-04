using System;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Shell;
using System.Windows.Threading;
using Fetchly.App.Services;
using Fetchly.App.Views;
using Fetchly.Core;

namespace Fetchly.App;

public partial class MainWindow : Window
{
    private readonly MainViewModel _vm;
    private readonly AppServices _svc;
    private readonly TrayService _tray;
    private ClipboardMonitor? _clip;
    private bool _exiting;
    private AddLinksWindow? _addDialog;

    public MainWindow()
    {
        InitializeComponent();
        _svc = App.Services;
        _vm = new MainViewModel(_svc) { ShowAddLinks = ShowAddLinks };
        DataContext = _vm;
        WindowEffects.Hook(this);

        foreach (var v in new FrameworkElement[] { DownloadsPage, GrabberPage, HistoryPage, LogPage, SettingsPage }) v.DataContext = _vm;

        // restore window geometry
        var s = _svc.Settings;
        var work = SystemParameters.WorkArea;
        MinWidth = Math.Min(MinWidth, work.Width);
        MinHeight = Math.Min(MinHeight, work.Height);
        Width = Math.Clamp(s.WindowWidth, MinWidth, work.Width);
        Height = Math.Clamp(s.WindowHeight, MinHeight, work.Height);
        if (s.WindowLeft is { } l && s.WindowTop is { } t && IsOnScreen(l, t))
        {
            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = l; Top = t;
        }
        else WindowStartupLocation = WindowStartupLocation.CenterScreen;
        if (s.WindowMaximized) WindowState = WindowState.Maximized;

        _tray = new TrayService();
        _tray.OpenRequested += () => Dispatcher.BeginInvoke(ShowFromTray);
        _tray.ExitRequested += () => Dispatcher.BeginInvoke(ExitApp);
        _tray.AddFromClipboardRequested += () => Dispatcher.BeginInvoke(() => ShowAddLinks(null));
        _tray.ToggleQueueRequested += () => Dispatcher.BeginInvoke(() => { if (_svc.Manager.IsRunning) _svc.Manager.Stop(); else _svc.Manager.Start(); });
        _vm.Notification += (title, text) => _tray.Notify(title, text);

        _svc.Manager.QueueFinished += () => Dispatcher.BeginInvoke(OnQueueFinished);
        _vm.PropertyChanged += OnVmChanged;
        Application.Current.SessionEnding += (_, _) => { _exiting = true; try { _svc.Manager.SaveNow(); } catch { } };
        StateChanged += (_, _) => { if (WindowState == WindowState.Minimized && s.MinimizeToTray) Hide(); };

        Loaded += (_, _) => SyncPage();
    }

    private static bool IsOnScreen(double l, double t)
        => l > SystemParameters.VirtualScreenLeft - 100 && t > SystemParameters.VirtualScreenTop - 20
           && l < SystemParameters.VirtualScreenLeft + SystemParameters.VirtualScreenWidth - 100
           && t < SystemParameters.VirtualScreenTop + SystemParameters.VirtualScreenHeight - 100;

    /// <summary>Used for "--minimized" starts: create the window but keep it hidden in the tray.</summary>
    public void StartHidden()
    {
        new System.Windows.Interop.WindowInteropHelper(this).EnsureHandle();   // creates the HWND (clipboard monitor, theming) without showing
    }

    // ------------------------------------------------------------------ navigation & status

    private void OnVmChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(MainViewModel.Page): SyncPage(); break;
            case nameof(MainViewModel.DownloadCount):
                DownloadsBadge.Visibility = _vm.DownloadCount > 0 ? Visibility.Visible : Visibility.Collapsed;
                break;
            case nameof(MainViewModel.GrabberCount):
                GrabberBadge.Visibility = _vm.GrabberCount > 0 ? Visibility.Visible : Visibility.Collapsed;
                break;
            case nameof(MainViewModel.OverallProgress):
            case nameof(MainViewModel.QueueRunning):
                UpdateTaskbar();
                break;
            case nameof(MainViewModel.SpeedText):
                _tray.SetTooltip(_svc.Manager.ActiveCount > 0 ? $"Fetchly – {_vm.SpeedText}" : "Fetchly");
                break;
        }
    }

    private void UpdateTaskbar()
    {
        _tray.SetRunning(_vm.QueueRunning);
        if (_svc.Manager.ActiveCount > 0)
        {
            Taskbar.ProgressState = TaskbarItemProgressState.Normal;
            Taskbar.ProgressValue = _vm.OverallProgress;
        }
        else Taskbar.ProgressState = TaskbarItemProgressState.None;
    }

    private void SyncPage()
    {
        DownloadsPage.Visibility = _vm.Page == AppPage.Downloads ? Visibility.Visible : Visibility.Collapsed;
        GrabberPage.Visibility = _vm.Page == AppPage.Grabber ? Visibility.Visible : Visibility.Collapsed;
        HistoryPage.Visibility = _vm.Page == AppPage.History ? Visibility.Visible : Visibility.Collapsed;
        LogPage.Visibility = _vm.Page == AppPage.Log ? Visibility.Visible : Visibility.Collapsed;
        SettingsPage.Visibility = _vm.Page == AppPage.Settings ? Visibility.Visible : Visibility.Collapsed;
    }

    // ------------------------------------------------------------------ add links

    private void NewLinks_Executed(object sender, System.Windows.Input.ExecutedRoutedEventArgs e) => ShowAddLinks(null);

    public void ShowAddLinks(string? initialText)
    {
        if (_addDialog != null) { _addDialog.Activate(); return; }
        ShowFromTray();
        var dlg = new AddLinksWindow(_svc.Settings, initialText) { Owner = this };
        _addDialog = dlg;
        try
        {
            if (dlg.ShowDialog() == true && dlg.Result != null) _vm.AddLinks(dlg.Result);
        }
        finally { _addDialog = null; }
    }

    /// <summary>Command line arguments / second-instance requests: URLs, link files, or just "show the window".</summary>
    public void HandleExternalRequest(string[] args)
    {
        ShowFromTray();
        var text = new System.Text.StringBuilder();
        foreach (var a in args)
        {
            if (File.Exists(a) && LinkImport.IsImportable(a))
            {
                try
                {
                    foreach (var r in LinkImport.FromFile(a))
                    {
                        r.Source = "File";
                        if (LinkParser.ExtractUrls(r.Text).Count > 0 || r.TorrentFiles.Count > 0) _vm.AddLinks(r);
                    }
                }
                catch (Exception ex) { _vm.Toast($"Could not read {Path.GetFileName(a)}: {ex.Message}", true); }
            }
            else text.AppendLine(a);
        }
        if (LinkParser.ExtractUrls(text.ToString()).Count > 0) _vm.AddLinks(new AddLinksRequest { Text = text.ToString(), Source = "Command line" });
    }

    private void OnClipboardText(string text)
    {
        if (!_svc.Settings.ClipboardMonitor || _clip == null) return;
        Dispatcher.BeginInvoke(() =>
        {
            var urls = _clip.FilterNew(text);
            if (urls.Count == 0) return;
            _vm.AddLinks(new AddLinksRequest { Urls = urls, Source = "Clipboard" });
            _vm.Toast(urls.Count == 1 ? "Link copied – checking it in Link Grabber" : $"{urls.Count} links copied – checking them in Link Grabber");
        });
    }

    // ------------------------------------------------------------------ drag & drop

    protected override void OnDragEnter(DragEventArgs e)
    {
        base.OnDragEnter(e);
        if (CanAccept(e)) DropOverlay.Visibility = Visibility.Visible;
    }

    protected override void OnDragOver(DragEventArgs e)
    {
        base.OnDragOver(e);
        e.Effects = CanAccept(e) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    protected override void OnDragLeave(DragEventArgs e)
    {
        base.OnDragLeave(e);
        DropOverlay.Visibility = Visibility.Collapsed;
    }

    protected override void OnDrop(DragEventArgs e)
    {
        base.OnDrop(e);
        DropOverlay.Visibility = Visibility.Collapsed;
        if (e.Data.GetDataPresent(DataFormats.FileDrop) && e.Data.GetData(DataFormats.FileDrop) is string[] files)
            HandleExternalRequest(files.Where(LinkImport.IsImportable).ToArray());
        else
        {
            string? text = null;
            if (e.Data.GetDataPresent(DataFormats.UnicodeText)) text = e.Data.GetData(DataFormats.UnicodeText) as string;
            else if (e.Data.GetDataPresent("UniformResourceLocator")) text = e.Data.GetData("UniformResourceLocator") as string;
            if (!string.IsNullOrWhiteSpace(text)) ShowAddLinks(text);
        }
        e.Handled = true;
    }

    private static bool CanAccept(DragEventArgs e)
        => e.Data.GetDataPresent(DataFormats.UnicodeText) || e.Data.GetDataPresent("UniformResourceLocator")
           || (e.Data.GetDataPresent(DataFormats.FileDrop) && e.Data.GetData(DataFormats.FileDrop) is string[] f && f.Any(LinkImport.IsImportable));

    // ------------------------------------------------------------------ queue finished / power

    private async void OnQueueFinished()
    {
        var action = _svc.Settings.AfterQueue;
        if (_svc.Settings.ShowNotifications) _tray.Notify("All downloads finished", $"Session total: {Fmt.Bytes(_svc.Manager.SessionBytes)}");
        if (action == AfterQueueAction.None) return;

        string what = action switch
        {
            AfterQueueAction.ExitApp => "Fetchly will close",
            AfterQueueAction.Sleep => "The PC will go to sleep",
            AfterQueueAction.Hibernate => "The PC will hibernate",
            _ => "The PC will shut down"
        };
        var cd = new CountdownWindow(what, 30);
        if (IsVisible) cd.Owner = this; else cd.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        bool go = cd.ShowDialog() == true;
        if (!go) { _vm.Toast("Cancelled"); return; }
        _svc.Manager.SaveNow();
        if (action == AfterQueueAction.ExitApp) { ExitApp(); return; }
        PowerService.Execute(action);
        await Task.Delay(1000);
    }

    // ------------------------------------------------------------------ lifecycle

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        _clip = new ClipboardMonitor(this);
        _clip.TextCopied += OnClipboardText;
    }

    private void ShowFromTray()
    {
        if (!IsVisible) Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
        Topmost = true; Topmost = false;     // bring to front reliably
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_exiting)
        {
            var s = _svc.Settings;
            if (s.CloseToTray)
            {
                e.Cancel = true;
                Hide();
                if (s.ShowNotifications) _tray.Notify("Fetchly is still running", "Downloads continue in the background. Use the tray icon to open or exit.");
                return;
            }
            if (s.ConfirmExitWhenActive && (_svc.Manager.RunningCount > 0))
            {
                if (!Dialogs.Confirm(this, "Downloads are running", "Closing Fetchly stops them. Progress is saved and you can resume later.", "Close Fetchly", "Keep downloading", true))
                { e.Cancel = true; return; }
            }
        }
        SaveWindowState();
        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        base.OnClosed(e);
        _clip?.Dispose();
        _tray.Dispose();
        _vm.Dispose();
        Application.Current.Shutdown();
    }

    private void SaveWindowState()
    {
        var s = _svc.Settings;
        s.WindowMaximized = WindowState == WindowState.Maximized;
        var b = RestoreBounds;
        if (!b.IsEmpty) { s.WindowWidth = b.Width; s.WindowHeight = b.Height; s.WindowLeft = b.Left; s.WindowTop = b.Top; }
        _svc.Store.SaveNow();
    }

    public void ExitApp()
    {
        if (_exiting) return;
        _exiting = true;
        Close();
    }
}
