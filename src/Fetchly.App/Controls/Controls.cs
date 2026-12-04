using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using Fetchly.Core;

namespace Fetchly.App.Controls;

/// <summary>Draws the per-connection progress of one download (JDownloader "chunk view").</summary>
public sealed class SegmentBar : FrameworkElement
{
    public static readonly DependencyProperty SegmentsProperty = DependencyProperty.Register(nameof(Segments), typeof(SegmentInfo[]), typeof(SegmentBar),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty TotalProperty = DependencyProperty.Register(nameof(Total), typeof(long), typeof(SegmentBar),
        new FrameworkPropertyMetadata(0L, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty DoneProperty = DependencyProperty.Register(nameof(Done), typeof(long), typeof(SegmentBar),
        new FrameworkPropertyMetadata(0L, FrameworkPropertyMetadataOptions.AffectsRender));

    public SegmentInfo[]? Segments { get => (SegmentInfo[]?)GetValue(SegmentsProperty); set => SetValue(SegmentsProperty, value); }
    public long Total { get => (long)GetValue(TotalProperty); set => SetValue(TotalProperty, value); }
    public long Done { get => (long)GetValue(DoneProperty); set => SetValue(DoneProperty, value); }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        if (w <= 0 || h <= 0) return;
        var track = (Brush)(TryFindResource("TrackBrush") ?? Brushes.Gray);
        var accent = (Brush)(TryFindResource("AccentBrush") ?? Brushes.DodgerBlue);
        var surface = (Brush)(TryFindResource("SurfaceBrush") ?? Brushes.Black);
        double r = Math.Min(4, h / 2);
        dc.DrawRoundedRectangle(track, null, new Rect(0, 0, w, h), r, r);

        var segs = Segments;
        long total = Total;
        if (segs != null && segs.Length > 0 && total > 0)
        {
            var clip = new RectangleGeometry(new Rect(0, 0, w, h), r, r);
            dc.PushClip(clip);
            foreach (var s in segs.Where(s => s.End != long.MaxValue))
            {
                double x0 = (double)s.Start / total * w;
                double done = Math.Max(0, Math.Min(s.Written, s.End + 1) - s.Start);
                double x1 = (double)(s.Start + done) / total * w;
                if (x1 > x0) dc.DrawRectangle(accent, null, new Rect(x0, 0, Math.Max(1, x1 - x0), h));
            }
            // thin separators between connections
            var pen = new Pen(surface, 1.5);
            foreach (var s in segs.Where(s => s.Start > 0))
            {
                double x = (double)s.Start / total * w;
                dc.DrawLine(pen, new Point(x, 0), new Point(x, h));
            }
            dc.Pop();
        }
        else if (total > 0 && Done > 0)
        {
            dc.PushClip(new RectangleGeometry(new Rect(0, 0, w, h), r, r));
            dc.DrawRectangle(accent, null, new Rect(0, 0, w * Math.Min(1.0, (double)Done / total), h));
            dc.Pop();
        }
    }
}

/// <summary>Sparkline with a soft gradient area – used for the live speed display.</summary>
public sealed class SpeedGraph : FrameworkElement
{
    public static readonly DependencyProperty SamplesProperty = DependencyProperty.Register(nameof(Samples), typeof(double[]), typeof(SpeedGraph),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public double[]? Samples { get => (double[]?)GetValue(SamplesProperty); set => SetValue(SamplesProperty, value); }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        if (w <= 2 || h <= 2) return;
        var accentBrush = TryFindResource("AccentBrush") as SolidColorBrush;
        var color = accentBrush?.Color ?? Colors.DodgerBlue;
        var grid = new Pen((Brush)(TryFindResource("BorderBrush") ?? Brushes.Gray), 1) { DashStyle = DashStyles.Dot };
        dc.DrawLine(grid, new Point(0, h - 0.5), new Point(w, h - 0.5));
        dc.DrawLine(grid, new Point(0, h / 2), new Point(w, h / 2));

        var s = Samples;
        if (s == null || s.Length < 2) return;
        double max = Math.Max(1, s.Max()) * 1.15;
        var pts = new List<Point>(s.Length);
        for (int i = 0; i < s.Length; i++)
            pts.Add(new Point(w * i / (s.Length - 1), h - 2 - (h - 4) * Math.Min(1, s[i] / max)));

        var fill = new StreamGeometry();
        using (var c = fill.Open())
        {
            c.BeginFigure(new Point(0, h), true, true);
            c.LineTo(pts[0], false, false);
            for (int i = 1; i < pts.Count; i++)
            {
                var prev = pts[i - 1]; var cur = pts[i];
                double mx = (prev.X + cur.X) / 2;
                c.BezierTo(new Point(mx, prev.Y), new Point(mx, cur.Y), cur, false, false);
            }
            c.LineTo(new Point(w, h), false, false);
        }
        fill.Freeze();
        var grad = new LinearGradientBrush(Color.FromArgb(90, color.R, color.G, color.B), Color.FromArgb(0, color.R, color.G, color.B), 90);
        dc.DrawGeometry(grad, null, fill);

        var line = new StreamGeometry();
        using (var c = line.Open())
        {
            c.BeginFigure(pts[0], false, false);
            for (int i = 1; i < pts.Count; i++)
            {
                var prev = pts[i - 1]; var cur = pts[i];
                double mx = (prev.X + cur.X) / 2;
                c.BezierTo(new Point(mx, prev.Y), new Point(mx, cur.Y), cur, true, false);
            }
        }
        line.Freeze();
        dc.DrawGeometry(null, new Pen(new SolidColorBrush(color), 2) { LineJoin = PenLineJoin.Round }, line);
    }
}

/// <summary>A labelled settings row: title + description on the left, the editing control on the right.</summary>
public sealed class SettingRow : ContentControl
{
    public static readonly DependencyProperty TitleProperty = DependencyProperty.Register(nameof(Title), typeof(string), typeof(SettingRow), new PropertyMetadata(""));
    public static readonly DependencyProperty DescriptionProperty = DependencyProperty.Register(nameof(Description), typeof(string), typeof(SettingRow), new PropertyMetadata(""));
    public static readonly DependencyProperty IsLastProperty = DependencyProperty.Register(nameof(IsLast), typeof(bool), typeof(SettingRow), new PropertyMetadata(false));
    public string Title { get => (string)GetValue(TitleProperty); set => SetValue(TitleProperty, value); }
    public string Description { get => (string)GetValue(DescriptionProperty); set => SetValue(DescriptionProperty, value); }
    public bool IsLast { get => (bool)GetValue(IsLastProperty); set => SetValue(IsLastProperty, value); }
    static SettingRow() { DefaultStyleKeyProperty.OverrideMetadata(typeof(SettingRow), new FrameworkPropertyMetadata(typeof(SettingRow))); }
}

// ----------------------------------------------------------------------------------- converters

public sealed class FileIconConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var name = value as string ?? "";
        return FileNameUtil.CategoryOf(name) switch
        {
            FileCategory.Video => "",
            FileCategory.Audio => "",
            FileCategory.Image => "",
            FileCategory.Archive => "",
            FileCategory.Document => "",
            FileCategory.Executable => "",
            _ => ""
        };
    }
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}

public sealed class FileIconMultiConverter : IMultiValueConverter
{
    private static readonly FileIconConverter Inner = new();
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        if (values.Length > 1 && values[1] is DownloadKind k && k == DownloadKind.Torrent) return "\uE753";
        return Inner.Convert(values.Length > 0 ? values[0] : "", targetType, parameter, culture);
    }
    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) => throw new NotSupportedException();
}

public sealed class PriorityTextConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value is LinkPriority p ? p switch
        {
            LinkPriority.Highest => "▲▲ Highest",
            LinkPriority.High => "▲ High",
            LinkPriority.Low => "▼ Low",
            LinkPriority.Lowest => "▼▼ Lowest",
            _ => ""
        } : "";
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}

public sealed class PercentConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value is double d ? $"{Math.Floor(d * 100):0}%" : "";
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}

public sealed class NullToCollapsedConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value == null || (value is string s && s.Length == 0) ? Visibility.Collapsed : Visibility.Visible;
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}

public sealed class InverseBoolConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => value is bool b ? !b : value!;
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => value is bool b ? !b : value!;
}

public sealed class BytesConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value is long l ? Fmt.Bytes(l) : value is int i ? Fmt.Bytes(i) : "";
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}

public sealed class EnumEqualsConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value != null && parameter != null && value.ToString() == parameter.ToString();
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => value is true && parameter != null ? Enum.Parse(targetType, parameter.ToString()!) : Binding.DoNothing;
}

/// <summary>Maps KB/s settings value to a display like "1.0 MB/s".</summary>
public sealed class KbSpeedConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value is long l ? Fmt.Bytes(l * 1024) + "/s" : value is double d ? Fmt.Bytes((long)d * 1024) + "/s" : "";
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}
