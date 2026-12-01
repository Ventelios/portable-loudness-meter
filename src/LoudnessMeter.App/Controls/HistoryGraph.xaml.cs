using System;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;

namespace LoudnessMeter.UI.Controls;

/// <summary>
/// Scrolling loudness history. Momentary is the accent line, short-term the neutral one,
/// with dashed references for broadcast / streaming / loud targets.
/// <para>
/// Every label is optional: as the control gets narrower or shorter, the legend, the
/// intermediate time ticks and finally the axis labels drop out, so the plot itself always
/// keeps its full width instead of being crowded by annotations.
/// </para>
/// </summary>
public sealed partial class HistoryGraph : UserControl
{
    private const int Capacity = 1800;          // 90 s at 20 updates/s
    private const double Min = -45.0;
    private const double Max = 3.0;
    private const int MaxPoints = 720;

    private readonly double[] _m = new double[Capacity];
    private readonly double[] _s = new double[Capacity];
    private int _count;
    private int _head;

    private readonly PointCollection _mPoints = new();
    private readonly PointCollection _sPoints = new();
    private readonly PointCollection _areaPoints = new();

    private double _left;
    private double _right;
    private double _top;
    private double _bottom;
    private double _plotHeight;

    public HistoryGraph()
    {
        InitializeComponent();

        LineMomentary.Points = _mPoints;
        LineShort.Points = _sPoints;
        Area.Points = _areaPoints;

        SizeChanged += (_, _) => { LayoutStatic(); Redraw(); };
        Loaded += (_, _) => { LayoutStatic(); Redraw(); };
    }

    public void Push(double momentary, double shortTerm)
    {
        _m[_head] = momentary;
        _s[_head] = shortTerm;
        _head = (_head + 1) % Capacity;
        if (_count < Capacity) _count++;
        Redraw();
    }

    public void Clear()
    {
        _count = 0;
        _head = 0;
        Array.Clear(_m);
        Array.Clear(_s);
        Redraw();
    }

    private void LayoutStatic()
    {
        double w = Layer.ActualWidth;
        double h = Layer.ActualHeight;

        // The control is inside a star-sized row, so it can get very small mid-resize.
        // Collapse the geometry rather than leaving the previous frame on screen.
        if (w < 40 || h < 24)
        {
            _left = _right = _top = _bottom = 0;
            _plotHeight = 0;
            return;
        }

        bool showLegend = w >= 460;
        bool showAxis = w >= 260 && h >= 68;
        bool showTime = h >= 84;
        bool showAllTimes = w >= 430;

        _left = showAxis ? 32 : 10;
        _right = Math.Max(_left + 1, w - 6);
        _top = showLegend ? 20 : 6;
        _bottom = Math.Max(_top + 1, h - (showTime ? 18 : 4));
        _plotHeight = _bottom - _top;

        // The -14 and -9 references are only 5 LU apart, so their 14 px labels need roughly
        // 154 px of plot height before they stop sitting on top of each other. Below that the
        // dashed lines stay and the labels go.
        bool showRefLabels = _plotHeight >= 154 && w >= 200;

        // Below this the five gridlines would sit ~13 px apart and read as noise.
        bool sparseAxis = _plotHeight < 72;

        Line?[] grids = { Grid0, Grid1, Grid2, Grid3, Grid4 };
        TextBlock[] axes = { Axis0, Axis1, Axis2, Axis3, Axis4 };
        double[] values = { 0, -10, -20, -30, -40 };

        for (int i = 0; i < grids.Length; i++)
        {
            double y = MapY(values[i]);
            bool keep = !sparseAxis || i % 2 == 0;

            Line? line = grids[i];
            if (line is not null)
            {
                line.Visibility = keep ? Visibility.Visible : Visibility.Collapsed;
                if (keep)
                {
                    line.X1 = _left; line.X2 = _right;
                    line.Y1 = y; line.Y2 = y;
                }
            }

            axes[i].Visibility = showAxis && keep ? Visibility.Visible : Visibility.Collapsed;
            Canvas.SetLeft(axes[i], 0);
            Canvas.SetTop(axes[i], Math.Max(0, y - 8));
        }

        PlaceRef(Ref23, Ref23Text, -23, showRefLabels);
        PlaceRef(Ref14, Ref14Text, -14, showRefLabels);
        PlaceRef(Ref9, Ref9Text, -9, showRefLabels);

        Visibility legend = showLegend ? Visibility.Visible : Visibility.Collapsed;
        LegendMomentary.Visibility = legend;
        LegendShort.Visibility = legend;

        if (showLegend)
        {
            Canvas.SetLeft(LegendShort, Math.Max(_left, _right - 52));
            Canvas.SetTop(LegendShort, 0);
            Canvas.SetLeft(LegendMomentary, Math.Max(_left, _right - 142));
            Canvas.SetTop(LegendMomentary, 0);
        }

        TimeNow.Visibility = showTime ? Visibility.Visible : Visibility.Collapsed;
        Time90.Visibility = showTime ? Visibility.Visible : Visibility.Collapsed;
        Time30.Visibility = showTime && showAllTimes ? Visibility.Visible : Visibility.Collapsed;
        Time60.Visibility = showTime && showAllTimes ? Visibility.Visible : Visibility.Collapsed;

        if (!showTime) return;

        PlaceTime(Time90, 90, w);
        PlaceTime(Time60, 60, w);
        PlaceTime(Time30, 30, w);
        PlaceTime(TimeNow, 0, w);
    }

    private void PlaceRef(Line line, TextBlock label, double value, bool showLabel)
    {
        double y = MapY(value);
        line.X1 = _left; line.X2 = _right;
        line.Y1 = y; line.Y2 = y;

        label.Visibility = showLabel ? Visibility.Visible : Visibility.Collapsed;
        Canvas.SetLeft(label, _left + 6);
        Canvas.SetTop(label, Math.Max(0, y - 15));
    }

    private void PlaceTime(TextBlock label, int seconds, double width)
    {
        double span = _right - _left;
        double x = _right - seconds * (span / 90.0);
        label.Width = 60;
        label.TextAlignment = TextAlignment.Center;
        Canvas.SetLeft(label, Math.Clamp(x - 30, _left - 6, Math.Max(_left - 6, width - 62)));
        Canvas.SetTop(label, _bottom + 2);
    }

    private void Redraw()
    {
        _mPoints.Clear();
        _sPoints.Clear();
        _areaPoints.Clear();

        if (_count < 2 || _right <= _left || _plotHeight <= 2)
        {
            LineMomentary.Visibility = Visibility.Collapsed;
            LineShort.Visibility = Visibility.Collapsed;
            Area.Visibility = Visibility.Collapsed;
            return;
        }

        LineMomentary.Visibility = Visibility.Visible;
        LineShort.Visibility = Visibility.Visible;
        Area.Visibility = Visibility.Visible;

        double step = (_right - _left) / (Capacity - 1);
        int stride = Math.Max(1, _count / MaxPoints);

        bool first = true;
        double firstX = 0, lastX = 0;

        for (int i = 0; i < _count; i += stride)
        {
            double x = _right - (_count - 1 - i) * step;
            double ym = MapY(Safe(_m[Index(i)]));
            double ys = MapY(Safe(_s[Index(i)]));

            _mPoints.Add(new Point(x, ym));
            _sPoints.Add(new Point(x, ys));

            if (first) { firstX = x; first = false; }
            lastX = x;
        }

        if (!first)
        {
            _areaPoints.Add(new Point(firstX, _bottom));
            for (int i = 0; i < _mPoints.Count; i++) _areaPoints.Add(_mPoints[i]);
            _areaPoints.Add(new Point(lastX, _bottom));
        }
    }

    private int Index(int i) => (_head - _count + i + Capacity * 2) % Capacity;

    private double MapY(double value)
    {
        double v = Math.Clamp(value, Min, Max);
        return _top + (Max - v) / (Max - Min) * _plotHeight;
    }

    private static double Safe(double value)
        => double.IsNaN(value) || double.IsInfinity(value) ? Min : value;
}
