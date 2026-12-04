using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Data;
using System.Windows.Threading;
using Fetchly.App.Services;
using Fetchly.Core;

namespace Fetchly.App;

public enum AppPage { Downloads, Grabber, History, Log, Settings }

public sealed class ToastMessage
{
    public string Text { get; init; } = "";
    public bool IsError { get; init; }
}

public sealed class MainViewModel : ObservableObject
{
    public AppServices Services { get; }
    public AppSettings Settings => Services.Settings;
    public DownloadManager Manager => Services.Manager;
    public LinkGrabber Grabber => Services.Grabber;
    public AccountManager Accounts => Services.Accounts;

    public ICollectionView DownloadsView { get; }
    public ICollectionView GrabberView { get; }
    public ObservableCollection<ToastMessage> Toasts { get; } = new();

    private readonly DispatcherTimer _timer;
    private readonly Queue<double> _samples = new();
    private const int SampleCount = 60;

    /// <summary>Set by the main window so any view can open the "Add links" dialog.</summary>
    public Action<string?>? ShowAddLinks { get; set; }

    public MainViewModel(AppServices services)
    {
        Services = services;
        DownloadsView = MakeView(Manager.List);
        GrabberView = MakeView(Grabber.List);

        for (int i = 0; i < SampleCount; i++) _samples.Enqueue(0);
        SpeedSamples = _samples.ToArray();

        Grabber.BusyChanged += busy => UiContext.BeginInvoke(() => GrabberBusy = busy);
        Grabber.BatchCompleted += r => UiContext.BeginInvoke(() => OnBatchCompleted(r));
        Manager.ItemFinished += i => UiContext.BeginInvoke(() => OnItemFinished(i));
        Manager.ItemFailed += i => UiContext.BeginInvoke(() => OnItemFailed(i));
        Manager.PackageProcessed += (status, pkg) => UiContext.BeginInvoke(() => Toast($"{pkg.Name}: {status}", status.StartsWith("Extraction failed")));

        _timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(500) };
        _timer.Tick += (_, _) => Tick();
        _timer.Start();
        Tick();
    }

    private ICollectionView MakeView(PackageList list)
    {
        var view = new ListCollectionView(list.FlatItems);
        view.GroupDescriptions.Add(new PropertyGroupDescription(nameof(DownloadItem.Package)));
        view.Filter = o => Matches(o as DownloadItem);
        return view;
    }

    private bool Matches(DownloadItem? i)
    {
        if (i == null) return false;
        var q = _search;
        if (string.IsNullOrWhiteSpace(q)) return true;
        return i.DisplayName.Contains(q, StringComparison.OrdinalIgnoreCase)
               || i.Url.Contains(q, StringComparison.OrdinalIgnoreCase)
               || (i.Package?.Name.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false)
               || i.StatusText.Contains(q, StringComparison.OrdinalIgnoreCase);
    }

    // ------------------------------------------------------------ state

    private AppPage _page = AppPage.Downloads;
    public AppPage Page { get => _page; set { if (Set(ref _page, value)) RaiseMany(nameof(PageIndex)); } }
    public int PageIndex { get => (int)_page; set => Page = (AppPage)Math.Clamp(value, 0, 4); }

    private string _search = "";
    public string SearchText
    {
        get => _search;
        set { if (Set(ref _search, value)) { DownloadsView.Refresh(); GrabberView.Refresh(); } }
    }

    private bool _grabberBusy;
    public bool GrabberBusy { get => _grabberBusy; private set => Set(ref _grabberBusy, value); }

    private int _grabberCount;
    public int GrabberCount { get => _grabberCount; private set => Set(ref _grabberCount, value); }

    private int _downloadCount;
    public int DownloadCount { get => _downloadCount; private set => Set(ref _downloadCount, value); }

    private double[] _speedSamples = Array.Empty<double>();
    public double[] SpeedSamples { get => _speedSamples; private set => Set(ref _speedSamples, value); }

    private string _speedText = "0 B/s", _activeText = "Idle", _remainingText = "", _sessionText = "", _limitText = "", _uploadText = "";
    public string UploadText { get => _uploadText; private set => Set(ref _uploadText, value); }
    public string SpeedText { get => _speedText; private set => Set(ref _speedText, value); }
    public string ActiveText { get => _activeText; private set => Set(ref _activeText, value); }
    public string RemainingText { get => _remainingText; private set => Set(ref _remainingText, value); }
    public string SessionText { get => _sessionText; private set => Set(ref _sessionText, value); }
    public string LimitText { get => _limitText; private set => Set(ref _limitText, value); }

    private double _overallProgress;
    public double OverallProgress { get => _overallProgress; private set => Set(ref _overallProgress, value); }

    private bool _running;
    public bool QueueRunning { get => _running; private set => Set(ref _running, value); }

    private bool _scheduleBlocked;
    public bool ScheduleBlocked { get => _scheduleBlocked; private set => Set(ref _scheduleBlocked, value); }

    private void Tick()
    {
        var m = Manager;
        QueueRunning = m.IsRunning;
        ScheduleBlocked = m.ScheduleBlocked && m.IsRunning;
        _samples.Dequeue();
        _samples.Enqueue(m.TotalSpeed);
        SpeedSamples = _samples.ToArray();
        SpeedText = m.TotalSpeed > 0 ? Fmt.Speed(m.TotalSpeed) : "0 B/s";
        ActiveText = m.ActiveCount > 0 ? $"{m.RunningCount} active" : (m.IsRunning ? (m.ScheduleBlocked ? "Waiting for schedule" : "Waiting") : "Idle");
        if (m.SeedingCount > 0) ActiveText = (m.RunningCount > 0 ? ActiveText + " · " : "") + $"{m.SeedingCount} seeding";
        UploadText = m.TotalUploadSpeed > 0 ? "↑ " + Fmt.Speed(m.TotalUploadSpeed) : "";
        RemainingText = m.RemainingBytes > 0
            ? $"{Fmt.Bytes(m.RemainingBytes)} left" + (m.QueueEta != null ? $" · {Fmt.Eta(m.QueueEta)}" : "")
            : "Queue empty";
        SessionText = $"Session {Fmt.Bytes(m.SessionBytes)} · Total {Fmt.Bytes(Settings.LifetimeBytes)}";
        LimitText = m.EffectiveSpeedLimit > 0 ? $"Limit {Fmt.Speed(m.EffectiveSpeedLimit)}" : "No limit";
        GrabberCount = Grabber.List.ItemCount;
        DownloadCount = m.List.ItemCount;

        long total = 0, done = 0;
        foreach (var p in Grabber.List.SnapshotPackages()) p.Refresh();
        foreach (var p in m.List.SnapshotPackages()) { total += p.TotalSize; done += p.Downloaded; }
        OverallProgress = total > 0 ? Math.Clamp((double)done / total, 0, 1) : 0;
    }

    // ------------------------------------------------------------ toasts & events

    public void Toast(string text, bool error = false)
    {
        var t = new ToastMessage { Text = text, IsError = error };
        Toasts.Add(t);
        while (Toasts.Count > 4) Toasts.RemoveAt(0);
        _ = Task.Delay(error ? 7000 : 4500).ContinueWith(_ => Application.Current?.Dispatcher.BeginInvoke(() => Toasts.Remove(t)));
    }

    /// <summary>Raised when something worth a tray balloon happens.</summary>
    public event Action<string, string>? Notification;

    private void OnBatchCompleted(AddResult r)
    {
        if (r.Added > 0) Toast(r.ToString() + (Settings.AutoConfirmLinks ? "" : " — review them in Link Grabber"));
        else if (r.Duplicates > 0) Toast("Those links are already in your list");
        else if (r.Filtered > 0) Toast($"{r.Filtered} link(s) were removed by your filters");
        else Toast("No downloadable links found", true);
    }

    private DateTime _lastNotify = DateTime.MinValue;

    private void OnItemFinished(DownloadItem i)
    {
        // one balloon every few seconds at most (the end of the queue gets its own message), and not while the window is in front
        if (!Settings.ShowNotifications) return;
        if (Application.Current?.MainWindow is { IsActive: true }) return;
        if (DateTime.UtcNow - _lastNotify < TimeSpan.FromSeconds(6)) return;
        _lastNotify = DateTime.UtcNow;
        Notification?.Invoke("Download finished", i.DisplayName);
    }

    private void OnItemFailed(DownloadItem i)
    {
        Toast($"{i.DisplayName}: {i.Error}", true);
    }

    // ------------------------------------------------------------ adding links

    public async void AddLinks(AddLinksRequest req)
    {
        try
        {
            if (!(req.AutoConfirm || Settings.AutoConfirmLinks)) Page = AppPage.Grabber;
            await Grabber.AddAsync(req);
        }
        catch (Exception ex)
        {
            Log.Error("Adding links failed", ex);
            Toast("Could not add links: " + ex.Message, true);
        }
    }

    public void Dispose() => _timer.Stop();
}
