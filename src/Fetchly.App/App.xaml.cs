using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using Fetchly.App.Services;
using Fetchly.App.Views;
using Fetchly.Core;

namespace Fetchly.App;

#if DEBUG
internal sealed class BindingErrorListener : System.Diagnostics.TraceListener
{
    private readonly System.Text.StringBuilder _sb = new();
    public override void Write(string? message) => _sb.Append(message);
    public override void WriteLine(string? message)
    {
        _sb.Append(message);
        var text = _sb.ToString().Trim();
        _sb.Clear();
        if (text.Length > 0) Log.Warn("[binding] " + text);
    }
}
#endif

public partial class App : Application
{
    public static AppServices Services { get; private set; } = null!;
    private Mutex? _mutex;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        DispatcherUnhandledException += (_, args) =>
        {
            Log.Error("Unhandled UI exception", args.Exception);
            args.Handled = true;
            try { Dialogs.Error(MainWindow, "Something went wrong", args.Exception.Message + "\n\nDetails were written to the log."); } catch { }
        };
        AppDomain.CurrentDomain.UnhandledException += (_, args) => Log.Error("Unhandled exception", args.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, args) => { Log.Error("Unobserved task exception", args.Exception); args.SetObserved(); };

        // portable mode: a "portable.txt" next to the exe keeps all data beside it
        var exeDir = AppContext.BaseDirectory;
        if (File.Exists(Path.Combine(exeDir, "portable.txt"))) AppPaths.Override(Path.Combine(exeDir, "data"));

        var args = e.Args;
        bool minimized = args.Contains("--minimized", StringComparer.OrdinalIgnoreCase);
        var payload = args.Where(a => !a.StartsWith("--")).ToArray();

        _mutex = new Mutex(true, "Fetchly.SingleInstance." + Environment.UserName, out bool first);
        if (!first)
        {
            SingleInstance.SendToRunningInstance(payload);
            Shutdown();
            return;
        }

        Log.FileEnabled = true;
#if DEBUG
        // surface XAML binding mistakes in the log while developing
        System.Diagnostics.PresentationTraceSources.Refresh();
        System.Diagnostics.PresentationTraceSources.DataBindingSource.Listeners.Add(new BindingErrorListener());
        System.Diagnostics.PresentationTraceSources.DataBindingSource.Switch.Level = System.Diagnostics.SourceLevels.Error | System.Diagnostics.SourceLevels.Warning;
#endif
        UiContext.CheckAccess = () => Dispatcher.CheckAccess();
        UiContext.Send = a => Dispatcher.Invoke(a);
        UiContext.Post = a => Dispatcher.BeginInvoke(a);

        Services = new AppServices();
        ThemeManager.Apply(Services.Settings.Theme, Services.Settings.AccentColor);
        Services.Start();

        var window = new MainWindow();
        MainWindow = window;
        if (!minimized) window.Show();
        else window.StartHidden();

        SingleInstance.StartServer(lines => Dispatcher.BeginInvoke(() => window.HandleExternalRequest(lines)));
        if (payload.Length > 0) window.HandleExternalRequest(payload);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try { Services?.Dispose(); } catch (Exception ex) { Log.Error("Shutdown", ex); }
        try { _mutex?.ReleaseMutex(); } catch { }
        base.OnExit(e);
    }
}
