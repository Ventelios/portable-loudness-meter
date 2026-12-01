using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows;
using System.Windows.Media;

namespace LoudnessMeter.Controls;

/// <summary>Scrolling loudness history: momentary + short-term curves with reference lines.</summary>
public class HistoryGraph : FrameworkElement
{
    private const int Capacity = 2250;          // 90 s at 25 updates/s
    private const double MinLufs = -45.0;
    private const double MaxLufs = 3.0;
    private const double GutterLeft = 30.0;
    private const double GutterBottom = 15.0;
    private const double GutterRight = 4.0;
    private const double GutterTop = 6.0;

    private readonly double[] _m = new double[Capacity];
    private readonly double[] _s = new double[Capacity];
    private int _count;
    private int _head;

    private static readonly Pen GridPen = Freeze(new Pen(new SolidColorBrush(Color.FromRgb(0x1E, 0x24, 0x2E)), 1));
    private static readonly Pen BorderPen = Freeze(new Pen(new SolidColorBrush(Color.FromRgb(0x25, 0x2C, 0x38)), 1));
    private static readonly Brush PanelBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x0E, 0x12, 0x18)));
    private static readonly Brush LabelBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x5E, 0x6A, 0x78)));

    private static readonly Pen MPen = Freeze(new Pen(new SolidColorBrush(Color.FromRgb(0x35, 0xD0, 0xA5)), 1.6)
    { LineJoin = PenLineJoin.Round });
    private static readonly Pen SPen = Freeze(new Pen(new SolidColorBrush(Color.FromRgb(0x4C, 0x9A, 0xFF)), 1.9)
    { LineJoin = PenLineJoin.Round });
    private static readonly Brush MFill = Freeze(new LinearGradientBrush(
        Color.FromArgb(0x3A, 0x35, 0xD0, 0xA5), Color.FromArgb(0x00, 0x35, 0xD0, 0xA5), 90));

    private static readonly (double Value, Color Color, string Label)[] References =
    {
        (-23, Color.FromRgb(0x5B, 0x9B, 0x7A), "-23 广播"),
        (-14, Color.FromRgb(0x4C, 0x9A, 0xFF), "-14 流媒体"),
        (-9, Color.FromRgb(0xE8, 0xB0, 0x4B), "-9 偏响")
    };

    public void Add(double momentary, double shortTerm)
    {
        _m[_head] = momentary;
        _s[_head] = shortTerm;
        _head = (_head + 1) % Capacity;
        if (_count < Capacity) _count++;
        InvalidateVisual();
    }

    public void Clear()
    {
        _count = 0;
        _head = 0;
        Array.Clear(_m);
        Array.Clear(_s);
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth;
        double h = ActualHeight;
        if (w < 80 || h < 50) return;

        double plotLeft = GutterLeft + 2;
        double plotRight = w - GutterRight;
        double plotTop = GutterTop;
        double plotBottom = h - GutterBottom;
        double dataW = plotRight - plotLeft;
        double plotH = plotBottom - plotTop;

        dc.DrawRoundedRectangle(PanelBrush, BorderPen, new Rect(0, 0, w, h), 8, 8);

        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;

        for (double v = -40; v <= 0; v += 10)
        {
            double y = MapY(v, plotTop, plotH);
            dc.DrawLine(GridPen, new Point(plotLeft, y), new Point(plotRight, y));
            var ft = Text(v.ToString("0", CultureInfo.InvariantCulture), 9.5, dpi);
            dc.DrawText(ft, new Point(GutterLeft - 8 - ft.Width, y - ft.Height / 2));
        }

        foreach (var r in References)
        {
            double y = MapY(r.Value, plotTop, plotH);
            var pen = new Pen(new SolidColorBrush(Color.FromArgb(0x66, r.Color.R, r.Color.G, r.Color.B)), 1)
            {
                DashStyle = new DashStyle(new double[] { 5, 5 }, 0)
            };
            pen.Freeze();
            dc.DrawLine(pen, new Point(plotLeft, y), new Point(plotRight, y));

            var ft = Text(r.Label, 9.5, dpi, new SolidColorBrush(Color.FromArgb(0xAA, r.Color.R, r.Color.G, r.Color.B)));
            dc.DrawText(ft, new Point(plotLeft + 5, y - ft.Height - 1));
        }

        if (_count > 1)
        {
            double dx = dataW / (Capacity - 1);

            foreach (var (start, end) in BuildRuns(_m))
            {
                var area = new StreamGeometry();
                using (StreamGeometryContext ctx = area.Open())
                {
                    ctx.BeginFigure(new Point(X(start, dx, plotRight), plotBottom), true, true);
                    for (int i = start; i <= end; i++)
                        ctx.LineTo(new Point(X(i, dx, plotRight), MapY(_m[Index(i)], plotTop, plotH)), true, false);
                    ctx.LineTo(new Point(X(end, dx, plotRight), plotBottom), true, false);
                }

                area.Freeze();
                dc.DrawGeometry(MFill, null, area);
            }

            foreach (var (start, end) in BuildRuns(_s))
                dc.DrawGeometry(null, SPen, BuildLine(_s, start, end, dx, plotRight, plotTop, plotH));

            foreach (var (start, end) in BuildRuns(_m))
                dc.DrawGeometry(null, MPen, BuildLine(_m, start, end, dx, plotRight, plotTop, plotH));
        }

        DrawTimeAxis(dc, h, plotRight, dataW, dpi);
        DrawLegend(dc, plotRight, dpi);
    }

    private void DrawTimeAxis(DrawingContext dc, double h, double plotRight, double dataW, double dpi)
    {
        for (int sec = 0; sec <= 90; sec += 30)
        {
            double x = plotRight - sec * (dataW / 90.0);
            string label = sec == 0 ? "现在" : $"-{sec}s";
            var ft = Text(label, 9.5, dpi);
            double tx = Math.Clamp(x - ft.Width / 2, GutterLeft, plotRight - ft.Width);
            dc.DrawText(ft, new Point(tx, h - GutterBottom + 2));
        }
    }

    private void DrawLegend(DrawingContext dc, double plotRight, double dpi)
    {
        var s = Text("短时 3s", 9.5, dpi, new SolidColorBrush(Color.FromRgb(0x4C, 0x9A, 0xFF)));
        var m = Text("瞬时 400ms", 9.5, dpi, new SolidColorBrush(Color.FromRgb(0x35, 0xD0, 0xA5)));
        dc.DrawText(s, new Point(plotRight - s.Width - 4, 9));
        dc.DrawText(m, new Point(plotRight - s.Width - m.Width - 16, 9));
    }

    private List<(int Start, int End)> BuildRuns(double[] data)
    {
        var runs = new List<(int Start, int End)>(4);
        int runStart = -1;

        for (int i = 0; i < _count; i++)
        {
            bool valid = IsValid(data[Index(i)]);
            if (valid && runStart < 0) runStart = i;
            if (!valid && runStart >= 0)
            {
                if (i - 1 > runStart) runs.Add((runStart, i - 1));
                runStart = -1;
            }
        }

        if (runStart >= 0 && _count - 1 > runStart) runs.Add((runStart, _count - 1));
        return runs;
    }

    private StreamGeometry BuildLine(double[] data, int start, int end, double dx, double plotRight,
        double plotTop, double plotH)
    {
        var geo = new StreamGeometry();
        using (StreamGeometryContext ctx = geo.Open())
        {
            ctx.BeginFigure(new Point(X(start, dx, plotRight), MapY(data[Index(start)], plotTop, plotH)), false, false);
            for (int i = start + 1; i <= end; i++)
                ctx.LineTo(new Point(X(i, dx, plotRight), MapY(data[Index(i)], plotTop, plotH)), true, false);
        }

        geo.Freeze();
        return geo;
    }

    private int Index(int i) => (_head - _count + i + Capacity * 2) % Capacity;

    private double X(int i, double dx, double plotRight) => plotRight - (_count - 1 - i) * dx;

    private static double MapY(double v, double plotTop, double plotH)
    {
        v = Math.Clamp(v, MinLufs, MaxLufs);
        return plotTop + (MaxLufs - v) / (MaxLufs - MinLufs) * plotH;
    }

    private static bool IsValid(double v) => !double.IsNaN(v) && !double.IsInfinity(v) && v > MinLufs - 4;

    private FormattedText Text(string text, double size, double dpi, Brush? brush = null)
    {
        return new FormattedText(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
            new Typeface("Segoe UI"), size, brush ?? LabelBrush, dpi);
    }

    private static T Freeze<T>(T f) where T : Freezable
    {
        f.Freeze();
        return f;
    }
}
