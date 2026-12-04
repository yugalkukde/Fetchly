using System;
using System.Windows;
using System.Windows.Threading;
using Fetchly.App.Services;

namespace Fetchly.App.Views;

public partial class CountdownWindow : Window
{
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly string _what;
    private int _left;

    public CountdownWindow(string what, int seconds)
    {
        InitializeComponent();
        WindowEffects.Hook(this);
        _what = what;
        _left = seconds;
        Bar.Maximum = seconds;
        NowBtn.Content = "Do it now";
        Render();
        _timer.Tick += (_, _) =>
        {
            _left--;
            Render();
            if (_left <= 0) { _timer.Stop(); DialogResult = true; }
        };
        Loaded += (_, _) => _timer.Start();
        Closed += (_, _) => _timer.Stop();
    }

    private void Render()
    {
        Message.Text = $"{_what} in {_left} second{(_left == 1 ? "" : "s")}.";
        Bar.Value = Bar.Maximum - _left;
    }

    private void Now_Click(object sender, RoutedEventArgs e) { _timer.Stop(); DialogResult = true; }
}
