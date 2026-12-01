using System;
using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace LoudnessMeter.UI.Controls;

/// <summary>
/// Horizontal LUFS scale. The bar colour encodes the zone, the ticks mark the
/// broadcast / streaming / loud references.
/// <para>
/// The momentary value only changes ten times a second — that is the BS.1770 block cadence,
/// not a rendering problem — so driving the marker straight from it makes it hop. The marker
/// and its fill therefore follow the target with a short exponential ballistics instead of
/// snapping, which keeps the motion continuous without inventing values.
/// </para>
/// </summary>
public sealed partial class MeterBar : UserControl
{
    private const double Min = -40.0;
    private const double Max = 3.0;

    /// <summary>Follow time constant. Short enough to stay honest, long enough to look continuous.</summary>
    private const double EaseTau = 0.08;

    private double _target = double.NegativeInfinity;
    private double _shown = double.NegativeInfinity;

    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private double _lastFrame;
    private bool _animating;

    public MeterBar()
    {
        InitializeComponent();
        SizeChanged += (_, _) => Render();
        Loaded += (_, _) => Render();
        Unloaded += (_, _) => Stop();
    }

    public void SetValue(double lufs)
    {
        _target = lufs;

        // Appearing or disappearing jumps: gliding in from nowhere would misrepresent the level.
        if (!IsFinite(_shown) || !IsFinite(lufs))
        {
            _shown = lufs;
            Stop();
            Render();
            return;
        }

        Start();
    }

    private static bool IsFinite(double value) => !double.IsNaN(value) && !double.IsInfinity(value);

    private void Start()
    {
        if (_animating) return;
        _animating = true;
        _lastFrame = _clock.Elapsed.TotalSeconds;
        CompositionTarget.Rendering += OnFrame;
    }

    private void Stop()
    {
        if (!_animating) return;
        _animating = false;
        CompositionTarget.Rendering -= OnFrame;
    }

    private void OnFrame(object? sender, object e)
    {
        double now = _clock.Elapsed.TotalSeconds;
        double dt = now - _lastFrame;
        _lastFrame = now;

        // A dropped frame or a suspended session must not be turned into a huge step.
        if (dt <= 0 || dt > 0.2) dt = 1.0 / 60.0;

        if (!IsFinite(_target))
        {
            _shown = _target;
            Stop();
            Render();
            return;
        }

        _shown += (_target - _shown) * (1.0 - Math.Exp(-dt / EaseTau));

        if (Math.Abs(_target - _shown) < 0.005)
        {
            _shown = _target;
            Stop();
        }

        Render();
    }

    private double X(double value, double width) => (Math.Clamp(value, Min, Max) - Min) / (Max - Min) * width;

    private void Render()
    {
        double width = Layer.ActualWidth;
        if (width <= 2) return;

        Track.Width = width;

        double xWarn = X(-14, width);
        double xHot = X(-9, width);

        Canvas.SetLeft(WarnZone, xWarn);
        WarnZone.Width = Math.Max(0, xHot - xWarn);

        Canvas.SetLeft(HotZone, xHot);
        HotZone.Width = Math.Max(0, width - xHot);

        PlaceTick(TickBroadcast, LabelBroadcast, X(-23, width), width);
        PlaceTick(TickStream, LabelStream, xWarn, width);
        PlaceTick(TickLoud, LabelLoud, xHot, width);

        // The -14 and -9 ticks sit 5 LUFS apart, so their 40 px labels collide below ~344 px.
        // Drop the streaming label first, then all of them, instead of letting them overlap.
        LabelBroadcast.Visibility = width >= 150 ? Visibility.Visible : Visibility.Collapsed;
        LabelLoud.Visibility = LabelBroadcast.Visibility;
        LabelStream.Visibility = width >= 344 ? Visibility.Visible : Visibility.Collapsed;

        bool valid = IsFinite(_shown) && _shown > Min - 5;

        FillGood.Visibility = Visibility.Collapsed;
        FillWarn.Visibility = Visibility.Collapsed;
        FillHot.Visibility = Visibility.Collapsed;
        Marker.Visibility = valid ? Visibility.Visible : Visibility.Collapsed;

        if (!valid) return;

        double fill = Math.Max(0, X(_shown, width));
        Border? active = _shown > -9 ? FillHot : _shown > -14 ? FillWarn : FillGood;

        active.Width = fill;
        active.Visibility = Visibility.Visible;

        Canvas.SetLeft(Marker, Math.Clamp(fill - 1, 0, width - 2));
    }

    private static void PlaceTick(FrameworkElement tick, FrameworkElement label, double x, double width)
    {
        double snapped = Math.Round(x);
        Canvas.SetLeft(tick, Math.Min(snapped, Math.Max(0, width - 1)));
        Canvas.SetLeft(label, Math.Clamp(snapped - 20, 0, Math.Max(0, width - 40)));
    }
}
