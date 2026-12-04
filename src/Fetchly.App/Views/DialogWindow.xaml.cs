using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Fetchly.App.Services;

namespace Fetchly.App.Views;

public partial class DialogWindow : Window
{
    public int ResultIndex { get; private set; } = -1;
    public string? InputText => InputBox.Text;

    public DialogWindow(string title, string message, string[] buttons, int accentIndex = 0, int dangerIndex = -1, bool input = false,
        string initial = "", bool multiline = false)
    {
        InitializeComponent();
        WindowEffects.Hook(this);
        Title = "Fetchly";
        TitleText.Text = title;
        MessageText.Text = message;
        MessageText.Visibility = string.IsNullOrEmpty(message) ? Visibility.Collapsed : Visibility.Visible;
        if (input)
        {
            InputBox.Visibility = Visibility.Visible;
            InputBox.Text = initial;
            if (multiline)
            {
                InputBox.AcceptsReturn = true;
                InputBox.MinHeight = 110;
                InputBox.TextWrapping = TextWrapping.Wrap;
                InputBox.VerticalContentAlignment = VerticalAlignment.Top;
            }
            InputBox.MinWidth = 340;
            Loaded += (_, _) => { InputBox.Focus(); InputBox.SelectAll(); };
        }
        for (int i = 0; i < buttons.Length; i++)
        {
            int idx = i;
            var b = new Button
            {
                Content = buttons[i],
                MinWidth = 92,
                Margin = new Thickness(i == 0 ? 0 : 10, 0, 0, 0),
                IsDefault = i == accentIndex,
                IsCancel = i == buttons.Length - 1 && buttons.Length > 1 && i != accentIndex
            };
            if (i == accentIndex) b.Style = (Style)FindResource("AccentButton");
            else if (i == dangerIndex) b.Style = (Style)FindResource("DangerButton");
            b.Click += (_, _) => { ResultIndex = idx; DialogResult = true; };
            ButtonRow.Children.Add(b);
        }
        if (buttons.Length == 1) ((Button)ButtonRow.Children[0]).IsCancel = true;
        PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) { ResultIndex = -1; DialogResult = false; } };
    }
}

public static class Dialogs
{
    private static Window? Owner(Window? w) => w != null && w.IsLoaded ? w : Application.Current?.MainWindow is { IsLoaded: true } m ? m : null;

    private static DialogWindow Make(Window? owner, string title, string msg, string[] buttons, int accent, int danger, bool input = false, string initial = "", bool multi = false)
    {
        var d = new DialogWindow(title, msg, buttons, accent, danger, input, initial, multi);
        var o = Owner(owner);
        if (o != null) d.Owner = o; else d.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        return d;
    }

    public static void Info(Window? owner, string title, string message) => Make(owner, title, message, new[] { "OK" }, 0, -1).ShowDialog();
    public static void Error(Window? owner, string title, string message) => Make(owner, title, message, new[] { "OK" }, 0, -1).ShowDialog();

    public static bool Confirm(Window? owner, string title, string message, string yes = "OK", string no = "Cancel", bool danger = false)
    {
        var d = Make(owner, title, message, new[] { yes, no }, danger ? -1 : 0, danger ? 0 : -1);
        d.ShowDialog();
        return d.ResultIndex == 0;
    }

    /// <summary>Returns the clicked button index, or -1 when cancelled.</summary>
    public static int Choose(Window? owner, string title, string message, params string[] buttons)
    {
        var d = Make(owner, title, message, buttons, 0, -1);
        d.ShowDialog();
        return d.ResultIndex;
    }

    public static string? Input(Window? owner, string title, string prompt, string initial = "", bool multiline = false, string ok = "OK")
    {
        var d = Make(owner, title, prompt, new[] { ok, "Cancel" }, 0, -1, true, initial, multiline);
        return d.ShowDialog() == true && d.ResultIndex == 0 ? d.InputText : null;
    }

    public static string? PickFolder(Window? owner, string? initial = null, string title = "Choose a folder")
    {
        var dlg = new Microsoft.Win32.OpenFolderDialog { Title = title, Multiselect = false };
        if (!string.IsNullOrEmpty(initial) && System.IO.Directory.Exists(initial)) dlg.InitialDirectory = initial;
        return dlg.ShowDialog(Owner(owner)) == true ? dlg.FolderName : null;
    }

    public static string[]? PickFiles(Window? owner, string filter, string title = "Choose files")
    {
        var dlg = new Microsoft.Win32.OpenFileDialog { Title = title, Filter = filter, Multiselect = true };
        return dlg.ShowDialog(Owner(owner)) == true ? dlg.FileNames : null;
    }
}
