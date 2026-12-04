using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using Fetchly.Core;
using Microsoft.Win32;

namespace Fetchly.App.Services;

/// <summary>Composition root: owns every long-lived service.</summary>
public sealed class AppServices : IDisposable
{
    public SettingsStore Store { get; }
    public AppSettings Settings => Store.Settings;
    public HttpClientProvider Http { get; }
    public AccountManager Accounts { get; }
    public DownloadManager Manager { get; }
    public LinkGrabber Grabber { get; }
    public RemoteServices Remote { get; }
    public FolderWatcher Watcher { get; }

    public AppServices()
    {
        Store = new SettingsStore();
        Http = new HttpClientProvider(Settings);
        Accounts = new AccountManager();
        Manager = new DownloadManager(Settings, Http, Accounts);
        Grabber = new LinkGrabber(Settings, Http, Manager, Accounts);
        Remote = new RemoteServices(Settings, Grabber, Manager);
        Watcher = new FolderWatcher(Settings, Grabber);
    }

    public void Start()
    {
        Manager.Load();
        Manager.StartScheduler();
        Remote.Apply();
        Settings.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(AppSettings.ClickNLoadEnabled) or nameof(AppSettings.ClickNLoadPort)
                or nameof(AppSettings.ApiEnabled) or nameof(AppSettings.ApiPort))
                Remote.Apply();
            if (e.PropertyName == nameof(AppSettings.StartWithWindows)) StartupRegistration.Set(Settings.StartWithWindows);
            if (e.PropertyName is nameof(AppSettings.Theme) or nameof(AppSettings.AccentColor)) ThemeManager.Apply(Settings.Theme, Settings.AccentColor);
        };
        if (Settings.StartDownloadsOnLaunch) Manager.Start();
    }

    public void Dispose()
    {
        try { Watcher.Dispose(); } catch { }
        try { Remote.Dispose(); } catch { }
        try { Manager.Dispose(); } catch { }
        try { Store.Dispose(); } catch { }
        try { Accounts.Save(); } catch { }
        try { Http.Dispose(); } catch { }
    }
}

public static class ThemeManager
{
    public static event Action? Changed;
    public static bool IsDark { get; private set; } = true;

    public static readonly (string name, string hex)[] Accents =
    {
        ("Azure", "#4C8DFF"), ("Violet", "#8B7BFF"), ("Pink", "#F0609C"), ("Red", "#F0555E"),
        ("Orange", "#F5883A"), ("Amber", "#E8A317"), ("Green", "#2DBE7E"), ("Teal", "#22B8CF"),
    };

    public static void Apply(string theme, string accentHex)
    {
        bool dark = theme switch
        {
            "Light" => false,
            "Dark" => true,
            _ => !SystemUsesLightTheme()
        };
        IsDark = dark;
        var res = Application.Current.Resources;
        res.MergedDictionaries[0] = new ResourceDictionary { Source = new Uri(dark ? "Themes/Dark.xaml" : "Themes/Light.xaml", UriKind.Relative) };

        Color accent;
        try { accent = (Color)ColorConverter.ConvertFromString(accentHex); }
        catch { accent = (Color)ColorConverter.ConvertFromString("#4C8DFF"); }
        double lum = (0.2126 * accent.R + 0.7152 * accent.G + 0.0722 * accent.B) / 255.0;
        res["AccentBrush"] = new SolidColorBrush(accent);
        res["AccentHoverBrush"] = new SolidColorBrush(Blend(accent, Colors.White, 0.18));
        res["AccentPressedBrush"] = new SolidColorBrush(Blend(accent, Colors.Black, 0.18));
        res["AccentSoftBrush"] = new SolidColorBrush(Color.FromArgb((byte)(dark ? 46 : 36), accent.R, accent.G, accent.B));
        res["AccentTextBrush"] = new SolidColorBrush(lum > 0.62 ? Color.FromRgb(0x10, 0x12, 0x16) : Colors.White);

        foreach (Window w in Application.Current.Windows) WindowEffects.ApplyDarkTitleBar(w, dark);
        Changed?.Invoke();
    }

    private static Color Blend(Color a, Color b, double t)
        => Color.FromRgb((byte)(a.R + (b.R - a.R) * t), (byte)(a.G + (b.G - a.G) * t), (byte)(a.B + (b.B - a.B) * t));

    private static bool SystemUsesLightTheme()
    {
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return (k?.GetValue("AppsUseLightTheme") as int? ?? 0) == 1;
        }
        catch { return false; }
    }
}

public static class WindowEffects
{
    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    public static void ApplyDarkTitleBar(Window w, bool dark)
    {
        var hwnd = new WindowInteropHelper(w).Handle;
        if (hwnd == IntPtr.Zero) return;
        int v = dark ? 1 : 0;
        if (DwmSetWindowAttribute(hwnd, 20, ref v, sizeof(int)) != 0) DwmSetWindowAttribute(hwnd, 19, ref v, sizeof(int));
    }

    /// <summary>Call from the window's SourceInitialized.</summary>
    public static void Hook(Window w)
    {
        w.SourceInitialized += (_, _) => ApplyDarkTitleBar(w, ThemeManager.IsDark);
    }
}

public static class StartupRegistration
{
    private const string Key = @"Software\Microsoft\Windows\CurrentVersion\Run";
    public static void Set(bool enabled)
    {
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(Key, true);
            if (k == null) return;
            if (enabled)
            {
                var exe = Environment.ProcessPath ?? Process.GetCurrentProcess().MainModule?.FileName;
                if (exe != null) k.SetValue("Fetchly", $"\"{exe}\" --minimized");
            }
            else k.DeleteValue("Fetchly", false);
        }
        catch (Exception ex) { Log.Warn("Could not update startup registration: " + ex.Message); }
    }

    public static bool IsEnabled()
    {
        try { using var k = Registry.CurrentUser.OpenSubKey(Key); return k?.GetValue("Fetchly") != null; }
        catch { return false; }
    }
}

public static class SingleInstance
{
    private static string PipeName => "Fetchly.Pipe." + Environment.UserName;

    public static void SendToRunningInstance(string[] args)
    {
        try
        {
            using var c = new NamedPipeClientStream(".", PipeName, PipeDirection.Out);
            c.Connect(3000);
            var text = args.Length == 0 ? "\n" : string.Join("\n", args);
            var bytes = Encoding.UTF8.GetBytes(text);
            c.Write(bytes, 0, bytes.Length);
        }
        catch (Exception ex) { Log.Warn("Could not reach running instance: " + ex.Message); }
    }

    public static void StartServer(Action<string[]> onMessage)
    {
        _ = Task.Run(async () =>
        {
            while (true)
            {
                try
                {
                    using var s = new NamedPipeServerStream(PipeName, PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
                    await s.WaitForConnectionAsync();
                    using var ms = new MemoryStream();
                    await s.CopyToAsync(ms);
                    var text = Encoding.UTF8.GetString(ms.ToArray());
                    onMessage(text.Split('\n', StringSplitOptions.RemoveEmptyEntries));
                }
                catch (Exception ex) { Log.Debug("Pipe server: " + ex.Message); await Task.Delay(500); }
            }
        });
    }
}

/// <summary>Listens for clipboard changes (WM_CLIPBOARDUPDATE).</summary>
public sealed class ClipboardMonitor : IDisposable
{
    [DllImport("user32.dll", SetLastError = true)] private static extern bool AddClipboardFormatListener(IntPtr hwnd);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool RemoveClipboardFormatListener(IntPtr hwnd);
    private const int WM_CLIPBOARDUPDATE = 0x031D;

    private readonly HwndSource _source;
    private readonly HashSet<string> _seen = new(StringComparer.OrdinalIgnoreCase);
    public event Action<string>? TextCopied;
    public bool Suppress { get; set; }

    /// <summary>Clipboard writes made by Fetchly itself (e.g. "Copy link") must not be re-imported.</summary>
    public static DateTime IgnoreUntilUtc { get; set; } = DateTime.MinValue;

    public ClipboardMonitor(Window w)
    {
        var hwnd = new WindowInteropHelper(w).EnsureHandle();
        _source = HwndSource.FromHwnd(hwnd)!;
        _source.AddHook(Hook);
        AddClipboardFormatListener(hwnd);
    }

    private IntPtr Hook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_CLIPBOARDUPDATE && !Suppress) _ = ReadAsync();
        return IntPtr.Zero;
    }

    private async Task ReadAsync()
    {
        if (DateTime.UtcNow < IgnoreUntilUtc) return;
        for (int i = 0; i < 6; i++)
        {
            try
            {
                if (Clipboard.ContainsText())
                {
                    var t = Clipboard.GetText();
                    if (!string.IsNullOrWhiteSpace(t) && t.Length < 2_000_000) TextCopied?.Invoke(t);
                }
                return;
            }
            catch (COMException) { await Task.Delay(60); }    // clipboard is locked by the copying app
            catch (ExternalException) { await Task.Delay(60); }
        }
    }

    /// <summary>Returns URLs that look like downloads and weren't offered before.</summary>
    public List<string> FilterNew(string text)
    {
        var res = new List<string>();
        foreach (var u in LinkParser.ExtractUrls(text))
        {
            if (!Uri.TryCreate(u, UriKind.Absolute, out var uri)) continue;
            bool looksLikeFile = uri.Scheme is "ftp" or "ftps" or "magnet" || FileNameUtil.HasKnownFileExtension(uri.AbsolutePath) || uri.AbsolutePath.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase);
            if (!looksLikeFile) continue;
            if (_seen.Add(u)) res.Add(u);
        }
        if (_seen.Count > 5000) _seen.Clear();
        return res;
    }

    public void Dispose()
    {
        try { RemoveClipboardFormatListener(_source.Handle); } catch { }
        try { _source.RemoveHook(Hook); } catch { }
    }
}

public sealed class TrayService : IDisposable
{
    private readonly System.Windows.Forms.NotifyIcon _icon;
    private readonly System.Windows.Forms.ToolStripMenuItem _toggle;

    public event Action? OpenRequested, ExitRequested, AddFromClipboardRequested, ToggleQueueRequested;

    public TrayService()
    {
        var menu = new System.Windows.Forms.ContextMenuStrip();
        menu.Items.Add("Open Fetchly", null, (_, _) => OpenRequested?.Invoke());
        menu.Items.Add("Add links from clipboard", null, (_, _) => AddFromClipboardRequested?.Invoke());
        _toggle = new System.Windows.Forms.ToolStripMenuItem("Start downloads", null, (_, _) => ToggleQueueRequested?.Invoke());
        menu.Items.Add(_toggle);
        menu.Items.Add(new System.Windows.Forms.ToolStripSeparator());
        menu.Items.Add("Exit", null, (_, _) => ExitRequested?.Invoke());

        System.Drawing.Icon? ico = null;
        try
        {
            var sri = Application.GetResourceStream(new Uri("pack://application:,,,/Assets/fetchly.ico"));
            if (sri != null) ico = new System.Drawing.Icon(sri.Stream);
        }
        catch { }
        _icon = new System.Windows.Forms.NotifyIcon
        {
            Icon = ico ?? System.Drawing.SystemIcons.Application,
            Text = "Fetchly",
            ContextMenuStrip = menu,
            Visible = true
        };
        _icon.MouseClick += (_, e) => { if (e.Button == System.Windows.Forms.MouseButtons.Left) OpenRequested?.Invoke(); };
    }

    public void SetRunning(bool running) => _toggle.Text = running ? "Stop downloads" : "Start downloads";
    public void SetTooltip(string text) { try { _icon.Text = text.Length > 63 ? text[..63] : text; } catch { } }

    public void Notify(string title, string text)
    {
        try { _icon.ShowBalloonTip(4000, title, text, System.Windows.Forms.ToolTipIcon.Info); } catch { }
    }

    public void Dispose()
    {
        _icon.Visible = false;
        _icon.Dispose();
    }
}

public static class PowerService
{
    [DllImport("powrprof.dll", SetLastError = true)]
    private static extern bool SetSuspendState(bool hibernate, bool force, bool disableWakeEvent);

    public static void Execute(AfterQueueAction action)
    {
        try
        {
            switch (action)
            {
                case AfterQueueAction.Shutdown:
                    Process.Start(new ProcessStartInfo("shutdown.exe", "/s /t 5 /c \"Fetchly: all downloads finished\"") { CreateNoWindow = true, UseShellExecute = false });
                    break;
                case AfterQueueAction.Sleep: SetSuspendState(false, false, false); break;
                case AfterQueueAction.Hibernate: SetSuspendState(true, false, false); break;
            }
        }
        catch (Exception ex) { Log.Error("Power action failed", ex); }
    }

    public static void AbortShutdown()
    {
        try { Process.Start(new ProcessStartInfo("shutdown.exe", "/a") { CreateNoWindow = true, UseShellExecute = false }); } catch { }
    }
}

public static class Shell
{
    public static void OpenFolder(string? path)
    {
        if (string.IsNullOrEmpty(path)) return;
        try
        {
            if (File.Exists(path)) Process.Start("explorer.exe", $"/select,\"{path}\"");
            else if (Directory.Exists(path)) Process.Start("explorer.exe", $"\"{path}\"");
            else
            {
                var dir = Path.GetDirectoryName(path);
                if (dir != null && Directory.Exists(dir)) Process.Start("explorer.exe", $"\"{dir}\"");
            }
        }
        catch (Exception ex) { Log.Warn("Could not open folder: " + ex.Message); }
    }

    public static void OpenFile(string? path)
    {
        if (string.IsNullOrEmpty(path)) return;
        if (Directory.Exists(path)) { OpenFolder(path); return; }       // multi-file torrents are folders
        if (!File.Exists(path)) return;
        try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); }
        catch (Exception ex) { Log.Warn("Could not open file: " + ex.Message); }
    }

    public static void OpenUrl(string url)
    {
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); } catch { }
    }
}
