using System;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using Fetchly.App.Services;
using Fetchly.Core;

namespace Fetchly.App.Views;

public partial class AccountEditorWindow : Window
{
    private readonly Account _acc;

    public AccountEditorWindow(Account acc)
    {
        InitializeComponent();
        WindowEffects.Hook(this);
        _acc = acc;
        HostBox.Text = acc.HostPattern;
        UserBox.Text = acc.Username;
        PassBox.Password = acc.Password;
        NoteBox.Text = acc.Note ?? "";
        EnabledBox.IsChecked = acc.Enabled;
        Loaded += (_, _) => HostBox.Focus();
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        var host = HostBox.Text.Trim();
        if (host.Length == 0) { Dialogs.Error(this, "Site is required", "Enter the site this login is for, e.g. example.com"); return; }
        if (UserBox.Text.Trim().Length == 0) { Dialogs.Error(this, "User name is required", "Enter the user name."); return; }
        _acc.HostPattern = host;
        _acc.Username = UserBox.Text.Trim();
        _acc.Password = PassBox.Password;
        _acc.Note = string.IsNullOrWhiteSpace(NoteBox.Text) ? null : NoteBox.Text.Trim();
        _acc.Enabled = EnabledBox.IsChecked == true;
        DialogResult = true;
    }
}

public partial class ScheduleEditorWindow : Window
{
    private readonly ScheduleRule _rule;
    private readonly CheckBox[] _days = new CheckBox[7];

    public ScheduleEditorWindow(ScheduleRule rule)
    {
        InitializeComponent();
        WindowEffects.Hook(this);
        _rule = rule;
        NameBox.Text = rule.Name;
        KindBox.SelectedIndex = rule.Kind == ScheduleKind.DownloadWindow ? 0 : 1;
        LimitBox.Text = rule.SpeedLimitKB.ToString();
        StartBox.Text = rule.Start.ToString(@"hh\:mm");
        EndBox.Text = rule.End.ToString(@"hh\:mm");
        // week starts on Monday in the UI
        var order = new[] { DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday, DayOfWeek.Friday, DayOfWeek.Saturday, DayOfWeek.Sunday };
        for (int i = 0; i < 7; i++)
        {
            var cb = new CheckBox { Content = order[i].ToString()[..3], IsChecked = rule.DayEnabled(order[i]), Margin = new Thickness(0, 0, 14, 0), Tag = order[i] };
            _days[i] = cb;
            DaysPanel.Children.Add(cb);
        }
    }

    private void Kind_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (LimitPanel != null) LimitPanel.Visibility = KindBox.SelectedIndex == 1 ? Visibility.Visible : Visibility.Collapsed;
    }

    private static bool TryTime(string s, out TimeSpan t)
        => TimeSpan.TryParseExact(s.Trim(), new[] { @"h\:mm", @"hh\:mm" }, CultureInfo.InvariantCulture, out t) && t < TimeSpan.FromHours(24);

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        if (!TryTime(StartBox.Text, out var start) || !TryTime(EndBox.Text, out var end))
        { Dialogs.Error(this, "Invalid time", "Please enter times as HH:mm, for example 23:30."); return; }
        long kb = 0;
        if (KindBox.SelectedIndex == 1 && (!long.TryParse(LimitBox.Text.Trim(), out kb) || kb < 1))
        { Dialogs.Error(this, "Invalid speed limit", "Enter a whole number of KB/s, at least 1."); return; }
        int days = 0;
        foreach (var d in _days) if (d.IsChecked == true) days |= 1 << (int)(DayOfWeek)d.Tag;
        if (days == 0) { Dialogs.Error(this, "No days selected", "Choose at least one day."); return; }
        _rule.Name = string.IsNullOrWhiteSpace(NameBox.Text) ? "Schedule" : NameBox.Text.Trim();
        _rule.Kind = KindBox.SelectedIndex == 0 ? ScheduleKind.DownloadWindow : ScheduleKind.SpeedLimitWindow;
        _rule.SpeedLimitKB = kb > 0 ? kb : _rule.SpeedLimitKB;
        _rule.Start = start; _rule.End = end; _rule.Days = days;
        DialogResult = true;
    }
}

public sealed class ConditionRow : ObservableObject
{
    private RuleField _field; private RuleOp _op; private string _value = "";
    public RuleField Field { get => _field; set => Set(ref _field, value); }
    public RuleOp Op { get => _op; set => Set(ref _op, value); }
    public string Value { get => _value; set => Set(ref _value, value); }
}

public partial class RuleEditorWindow : Window
{
    private readonly RuleBase _rule;
    private readonly bool _packagizer;
    private readonly ObservableCollection<ConditionRow> _rows = new();

    public RuleEditorWindow(RuleBase rule, bool packagizer)
    {
        InitializeComponent();
        WindowEffects.Hook(this);
        _rule = rule; _packagizer = packagizer;
        TitleText.Text = packagizer ? "Packagizer rule" : "Link filter";
        NameBox.Text = rule.Name;
        MatchBox.SelectedIndex = rule.MatchAll ? 0 : 1;
        foreach (var c in rule.Conditions) _rows.Add(new ConditionRow { Field = c.Field, Op = c.Op, Value = c.Value });
        if (_rows.Count == 0) _rows.Add(new ConditionRow { Field = RuleField.FileName, Op = RuleOp.Contains });
        CondList.ItemsSource = _rows;
        FilterPanel.Visibility = packagizer ? Visibility.Collapsed : Visibility.Visible;
        PackagizerPanel.Visibility = packagizer ? Visibility.Visible : Visibility.Collapsed;

        if (rule is LinkFilterRule f) ModeBox.SelectedIndex = f.Mode == FilterMode.Exclude ? 0 : 1;
        if (rule is PackagizerRule p)
        {
            PkgBox.Text = p.SetPackageName ?? "";
            FolderBox.Text = p.SetFolder ?? "";
            PassBox.Text = p.SetPassword ?? "";
            CommentBox.Text = p.SetComment ?? "";
            PrioBox.SelectedIndex = p.SetPriority switch { null => 0, LinkPriority.Highest => 1, LinkPriority.High => 2, LinkPriority.Normal => 3, LinkPriority.Low => 4, _ => 5 };
            EnabledBox.SelectedIndex = p.SetEnabled switch { null => 0, true => 1, false => 2 };
            AutoStartBox.SelectedIndex = p.SetAutoStart switch { null => 0, true => 1, false => 2 };
            ExtractBox.SelectedIndex = p.SetExtract switch { null => 0, true => 1, false => 2 };
            ConnBox.Text = (p.SetMaxConnections ?? 0).ToString();
        }
    }

    private void AddCondition_Click(object sender, RoutedEventArgs e) => _rows.Add(new ConditionRow { Field = RuleField.FileName, Op = RuleOp.Contains });

    private void RemoveCondition_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ConditionRow r } && _rows.Count > 1) _rows.Remove(r);
    }

    private void Browse_Click(object sender, RoutedEventArgs e)
    {
        var f = Dialogs.PickFolder(this, null, "Download folder for matching links");
        if (f != null) FolderBox.Text = f;
    }

    private static bool? Tri(int index) => index switch { 1 => true, 2 => false, _ => null };

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        var conds = _rows.Where(r => !string.IsNullOrWhiteSpace(r.Value)).ToList();
        if (conds.Count == 0) { Dialogs.Error(this, "Add a condition", "A rule needs at least one condition with a value."); return; }
        foreach (var c in conds.Where(c => c.Op is RuleOp.Regex or RuleOp.NotRegex))
        {
            try { _ = new System.Text.RegularExpressions.Regex(c.Value); }
            catch (ArgumentException ex) { Dialogs.Error(this, "Invalid regular expression", ex.Message); return; }
        }
        foreach (var c in conds.Where(c => c.Field == RuleField.Size))
            if (Fmt.ParseSize(c.Value) == null) { Dialogs.Error(this, "Invalid size", $"'{c.Value}' is not a size. Use something like 10MB or 500KB."); return; }

        _rule.Name = string.IsNullOrWhiteSpace(NameBox.Text) ? "Rule" : NameBox.Text.Trim();
        _rule.MatchAll = MatchBox.SelectedIndex == 0;
        _rule.Conditions = conds.Select(r => new RuleCondition { Field = r.Field, Op = r.Op, Value = r.Value.Trim() }).ToList();

        if (_rule is LinkFilterRule f) f.Mode = ModeBox.SelectedIndex == 0 ? FilterMode.Exclude : FilterMode.IncludeOnly;
        if (_rule is PackagizerRule p)
        {
            p.SetPackageName = Empty(PkgBox.Text);
            p.SetFolder = Empty(FolderBox.Text);
            p.SetPassword = Empty(PassBox.Text);
            p.SetComment = Empty(CommentBox.Text);
            p.SetPriority = PrioBox.SelectedIndex switch { 1 => LinkPriority.Highest, 2 => LinkPriority.High, 3 => LinkPriority.Normal, 4 => LinkPriority.Low, 5 => LinkPriority.Lowest, _ => null };
            p.SetEnabled = Tri(EnabledBox.SelectedIndex);
            p.SetAutoStart = Tri(AutoStartBox.SelectedIndex);
            p.SetExtract = Tri(ExtractBox.SelectedIndex);
            p.SetMaxConnections = int.TryParse(ConnBox.Text.Trim(), out var n) && n > 0 ? Math.Min(n, 32) : null;
            if (p.ActionSummary.Length == 0) { Dialogs.Error(this, "Nothing to do", "Set at least one action for this rule."); return; }
        }
        DialogResult = true;
    }

    private static string? Empty(string s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
}
