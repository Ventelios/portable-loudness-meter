using System;
using System.Globalization;
using System.Windows;
using System.Windows.Media;

namespace LoudnessMeter.Controls;

/// <summary>Horizontal LUFS bar with colour zones and a live marker.</summary>
public class MeterBar : FrameworkElement
{
    public static readonly DependencyProperty ValueProperty = DependencyProperty.Register(
        nameof(Value), typeof(double), typeof(MeterBar),
        new FrameworkPropertyMetadata(double.NegativeInfinity, FrameworkPropertyMetadataOptions.AffectsRender));

    private static readonly Brush TrackBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x15, 0x1A, 0x21)));
    private static readonly Pen TrackPen = Freeze(new Pen(new SolidColorBrush(Color.FromRgb(0x25, 0x2C, 0x38)), 1));
    private static readonly Brush ZoneWarn = Freeze(new SolidColorBrush(Color.FromArgb(0x40, 0xE8, 0xB0, 0x4B)));
    private static readonly Brush ZoneHot = Freeze(new SolidColorBrush(Color.FromArgb(0x40, 0xF0, 0x55, 0x3D)));
    private static readonly Brush LabelBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x67, 0x73, 0x82)));
    private static readonly Pen MarkerPen = Freeze(new Pen(Brushes.White, 2));

    private LinearGradientBrush? _gradient;
    private double _gradientWidth = -1;

    private const double Min = -40.0;
    private const double Max = 3.0;

    public double Value
    {
        get => (double)GetValue(ValueProperty);
        set => SetValue(ValueProperty, value);
    }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth;
        double h = ActualHeight;
        if (w < 20 || h < 20) return;

        const double barTop = 12;
        const double barH = 24;
        double labelY = barTop + barH + 5;

        var track = new Rect(0, barTop, w, barH);

        dc.DrawRoundedRectangle(TrackBrush, TrackPen, track, 5, 5);

        dc.PushClip(new RectangleGeometry(track, 5, 5));

        double xWarn = MapX(-14, w);
        double xHot = MapX(-9, w);
        dc.DrawRectangle(ZoneWarn, null, new Rect(xWarn, barTop, Math.Max(0, xHot - xWarn), barH));
        dc.DrawRectangle(ZoneHot, null, new Rect(xHot, barTop, Math.Max(0, w - xHot), barH));

        double v = Value;
        if (!double.IsNaN(v) && !double.IsInfinity(v))
        {
            double x = Math.Clamp(MapX(v, w), 0, w);
            if (x > 0.5)
            {
                // Absolute mapping keeps the colour scale tied to the full track width,
                // so -15 LUFS still shows the teal region instead of the red end.
                dc.DrawRectangle(GradientFor(w), null, new Rect(0, barTop, x, barH));
            }
        }

        dc.Pop();

        double[] ticks = { -40, -30, -23, -18, -14, -9, -3, 0 };
        foreach (double t in ticks)
        {
            double x = MapX(t, w);
            var pen = new Pen(new SolidColorBrush(Color.FromArgb(0x30, 0xFF, 0xFF, 0xFF)), 1);
            pen.Freeze();
            dc.DrawLine(pen, new Point(x, labelY - 3), new Point(x, labelY));
            DrawLabel(dc, t.ToString("0", CultureInfo.InvariantCulture), new Point(x, labelY + 1), 9.5, LabelBrush, true);
        }

        if (!double.IsNaN(v) && !double.IsInfinity(v))
        {
            double x = Math.Clamp(MapX(v, w), 1, w - 1);
            dc.DrawRectangle(Brushes.White, MarkerPen, new Rect(x - 1, barTop - 4, 2, barH + 8));
        }
    }

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        InvalidateVisual();
    }

    private static double MapX(double v, double w) => (Math.Clamp(v, Min, Max) - Min) / (Max - Min) * w;

    private static void DrawLabel(DrawingContext dc, string text, Point origin, double size, Brush brush, bool centered)
    {
        double dpi = 1.0;
        var ft = new FormattedText(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
            new Typeface("Segoe UI"), size, brush, dpi);
        dc.DrawText(ft, new Point(centered ? origin.X - ft.Width / 2 : origin.X, origin.Y));
    }

    private Brush GradientFor(double width)
    {
        if (_gradient is not null && Math.Abs(_gradientWidth - width) < 0.5) return _gradient;

        var brush = new LinearGradientBrush
        {
            MappingMode = BrushMappingMode.Absolute,
            StartPoint = new Point(0, 0),
            EndPoint = new Point(width, 0)
        };
        brush.GradientStops.Add(new GradientStop(Color.FromRgb(0x21, 0x7A, 0x63), 0.0));
        brush.GradientStops.Add(new GradientStop(Color.FromRgb(0x35, 0xD0, 0xA5), 0.62));
        brush.GradientStops.Add(new GradientStop(Color.FromRgb(0xE8, 0xB0, 0x4B), 0.84));
        brush.GradientStops.Add(new GradientStop(Color.FromRgb(0xF0, 0x55, 0x3D), 0.94));
        brush.GradientStops.Add(new GradientStop(Color.FromRgb(0xFF, 0x2D, 0x2D), 1.0));
        brush.Freeze();

        _gradient = brush;
        _gradientWidth = width;
        return brush;
    }

    private static T Freeze<T>(T freezable) where T : Freezable
    {
        freezable.Freeze();
        return freezable;
    }
}
