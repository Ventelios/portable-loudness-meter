using System;
using System.Globalization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using LoudnessMeter.Audio;
using LoudnessMeter.Dsp;

namespace LoudnessMeter;

public partial class MainWindow : Window
{
    private const double ExpandedHeight = 608;
    private const double MaxCompensationDb = 86.0;

    private static readonly Brush BrushTeal = Frozen(0x35, 0xD0, 0xA5);
    private static readonly Brush BrushRed = Frozen(0xFF, 0x4D, 0x3D);
    private static readonly Brush BrushAmber = Frozen(0xE8, 0xB0, 0x4B);
    private static readonly Brush BrushDotOn = Frozen(0x35, 0xD0, 0xA5);
    private static readonly Brush BrushDotIdle = Frozen(0x39, 0x42, 0x4E);

    private LoopbackCapture? _capture;
    private LoudnessAnalyzer? _analyzer;
    private readonly DispatcherTimer _timer;
    private bool _running;
    private bool _collapsed;

    private double _volumeDb;
    private double _volumePercent = 100.0;
    private bool _muted;
    private double _appliedGainDb = double.NaN;

    public MainWindow()
    {
        InitializeComponent();

        _timer = new DispatcherTimer(DispatcherPriority.Render)
        {
            Interval = TimeSpan.FromMilliseconds(40)
        };
        _timer.Tick += OnTick;
        _timer.Start();

        Closed += (_, _) => TearDown();
    }

    private void StartBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_running)
        {
            TearDown();
            SetIdle("已停止");
            return;
        }

        StartMeasuring();
    }

    public void StartMeasuring()
    {
        try
        {
            var analyzerRef = new LoudnessAnalyzer[1];
            var capture = new LoopbackCapture((buffer, frames) => analyzerRef[0]?.Process(buffer, frames));
            var analyzer = new LoudnessAnalyzer(capture.SampleRate, capture.Channels);
            analyzerRef[0] = analyzer;

            _capture = capture;
            _analyzer = analyzer;
            _appliedGainDb = double.NaN;

            RefreshVolume();
            ApplyCompensation();

            capture.Start();

            _running = true;
            StartBtn.Content = "停止";
            StatusText.Text = "测量中";
            StatusDot.Fill = BrushDotOn;
            DeviceText.Text =
                $"{capture.SampleRate / 1000.0:0.#} kHz · {capture.Channels} 声道 · {capture.BitsPerSample} bit 环回";
            Graph.Clear();
        }
        catch (Exception ex)
        {
            TearDown();
            MessageBox.Show(this,
                "无法开始采集系统声音：\n\n" + ex.Message +
                "\n\n请确认系统有可用的播放设备，并且没有被独占模式占用。",
                "响度计", MessageBoxButton.OK, MessageBoxImage.Warning);
            SetIdle("启动失败");
        }
    }

    private void ResetBtn_Click(object sender, RoutedEventArgs e)
    {
        _analyzer?.Reset();
        Graph.Clear();
        Meter.Value = double.NegativeInfinity;
        MVal.Text = "—";
        SVal.Text = "—";
        IVal.Text = "—";
        TPVal.Text = "—";
    }

    private void TopmostChip_Click(object sender, RoutedEventArgs e)
    {
        Topmost = TopmostChip.IsChecked == true;
    }

    private void CompChip_Click(object sender, RoutedEventArgs e)
    {
        ApplyCompensation();
    }

    private void CollapseBtn_Click(object sender, RoutedEventArgs e)
    {
        SetCollapsed(!_collapsed);
    }

    private void SetCollapsed(bool collapsed)
    {
        _collapsed = collapsed;

        if (collapsed)
        {
            MinHeight = 0;
            GraphRow.Height = new GridLength(0);
            Graph.Visibility = Visibility.Collapsed;
            Meter.Visibility = Visibility.Collapsed;
            CollapseBtn.Content = "展开";
            SizeToContent = SizeToContent.Height;
        }
        else
        {
            SizeToContent = SizeToContent.Manual;
            MinHeight = 520;
            GraphRow.Height = new GridLength(1, GridUnitType.Star);
            Graph.Visibility = Visibility.Visible;
            Meter.Visibility = Visibility.Visible;
            CollapseBtn.Content = "收起";
            Height = ExpandedHeight;
        }
    }

    private void OnTick(object? sender, EventArgs e)
    {
        if (_analyzer is null) return;

        // Poll the endpoint volume every frame: a 240 ms refresh made the compensation
        // lag behind the slider and the error leaked into the integrated value.
        RefreshVolume();
        ApplyCompensation();

        LoudnessAnalyzer.Snapshot s = _analyzer.GetSnapshot();

        MVal.Text = Format(s.Momentary);
        SVal.Text = Format(s.ShortTerm);
        IVal.Text = Format(s.Integrated);
        TPVal.Text = Format(s.TruePeakDb, sign: true);

        MVal.Foreground = s.Momentary > -9 ? BrushRed : BrushTeal;
        TPVal.Foreground = s.TruePeakDb > -1 ? BrushRed : BrushAmber;

        Meter.Value = s.Momentary;
        Graph.Add(s.Momentary, s.ShortTerm);

        ElapsedText.Text = "已测量 " + TimeSpan.FromSeconds(s.Seconds).ToString(@"hh\:mm\:ss", CultureInfo.InvariantCulture);

        if (_running)
        {
            bool compensating = CompChip.IsChecked == true;

            if (compensating && (_muted || _volumeDb <= -60))
                StatusText.Text = "系统静音，无法测量";
            else if (compensating && _volumeDb <= -44)
                StatusText.Text = "音量过低，建议调高以减少量化噪声";
            else if (s.Momentary < -60)
                StatusText.Text = "等待音频信号…";
            else
                StatusText.Text = "测量中";
        }
    }

    /// <summary>Reads the endpoint volume. Called a few times per second, not per frame.</summary>
    private void RefreshVolume()
    {
        if (_capture is null) return;

        _volumeDb = _capture.VolumeDb;
        _volumePercent = _capture.VolumeScalar * 100.0;
        _muted = _capture.IsMuted;
    }

    /// <summary>
    /// Loopback capture happens after the endpoint volume is applied, so the raw signal is
    /// scaled by whatever the volume slider says. Dividing that back out makes the reading
    /// depend only on the material. Verified empirically: 100/50/25 % all read identically.
    /// </summary>
    private void ApplyCompensation()
    {
        if (_capture is null) return;

        if (!_capture.HasVolumeControl)
        {
            _capture.SetInputGain(1.0);
            _appliedGainDb = 0.0;
            VolumeText.Text = "该设备无法读取音量 · 补偿不可用";
            return;
        }

        bool enabled = CompChip.IsChecked == true;
        double gainDb = enabled ? Math.Clamp(-_volumeDb, 0.0, MaxCompensationDb) : 0.0;

        if (double.IsNaN(_appliedGainDb) || Math.Abs(gainDb - _appliedGainDb) > 0.05)
        {
            _analyzer?.MarkDiscontinuity();
            _appliedGainDb = gainDb;
            _capture.SetInputGain(Math.Pow(10.0, gainDb / 20.0));
        }

        if (!enabled)
            VolumeText.Text = $"音量 {_volumePercent:0}% · 未补偿";
        else if (_muted || _volumeDb <= -60)
            VolumeText.Text = $"音量 {_volumePercent:0}% · 已静音";
        else if (gainDb >= MaxCompensationDb - 0.05)
            VolumeText.Text = $"音量 {_volumePercent:0}% · 补偿已到上限";
        else
            VolumeText.Text = $"音量 {_volumePercent:0}% · 已补偿 +{gainDb:0.0} dB";
    }

    private static string Format(double value, bool sign = false)
    {
        if (double.IsNaN(value) || double.IsInfinity(value) || value < -99) return "—";
        string text = value.ToString("0.0", CultureInfo.InvariantCulture);
        return sign && value > 0 ? "+" + text : text;
    }

    private void SetIdle(string status)
    {
        _running = false;
        StartBtn.Content = "开始测量";
        StatusText.Text = status;
        StatusDot.Fill = BrushDotIdle;
        DeviceText.Text = "";
        VolumeText.Text = "";
        MVal.Text = "—";
        SVal.Text = "—";
        IVal.Text = "—";
        Meter.Value = double.NegativeInfinity;
    }

    private void TearDown()
    {
        _running = false;
        try { _capture?.Dispose(); } catch { /* ignore */ }
        _capture = null;
        _analyzer = null;
        StartBtn.Content = "开始测量";
        StatusDot.Fill = BrushDotIdle;
    }

    private static SolidColorBrush Frozen(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    /// <summary>Fills the dashboard with plausible values (used by the --shot preview mode).</summary>
    public void ApplyDemoValues()
    {
        var rnd = new Random(20260101);
        double m = -18.0;
        for (int i = 0; i < 900; i++)
        {
            m += (rnd.NextDouble() - 0.48) * 2.4;
            m = Math.Clamp(m, -34.0, -8.5);
            Graph.Add(m, m - 1.4);
        }

        MVal.Text = "-15.2";
        SVal.Text = "-16.8";
        IVal.Text = "-17.4";
        TPVal.Text = "-0.3";
        Meter.Value = -15.2;
        StatusText.Text = "测量中";
        StatusDot.Fill = BrushDotOn;
        DeviceText.Text = "48 kHz · 2 声道 · 32 bit 环回";
        ElapsedText.Text = "已测量 00:02:47";
        VolumeText.Text = "音量 10% · 已补偿 +20.0 dB";
        StartBtn.Content = "停止";
    }

    /// <summary>Renders the live on-screen window to a PNG (used by the --smoke test).</summary>
    public void CaptureWindowTo(string path)
    {
        if (Content is not FrameworkElement root) return;

        int w = Math.Max(1, (int)Math.Ceiling(root.ActualWidth));
        int h = Math.Max(1, (int)Math.Ceiling(root.ActualHeight));

        var visual = new System.Windows.Media.DrawingVisual();
        using (DrawingContext dc = visual.RenderOpen())
        {
            dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(0x0A, 0x0C, 0x10)), null, new Rect(0, 0, w, h));
            dc.DrawRectangle(new VisualBrush(root), null, new Rect(0, 0, w, h));
        }

        var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);

        var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
        encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));
        using var stream = System.IO.File.Create(path);
        encoder.Save(stream);
    }

    /// <summary>Renders the dashboard offscreen to a PNG (used to eyeball layout without a display).</summary>
    public static void RenderShot(string path, bool collapsed = false)
    {
        double width = 820;
        double height = collapsed ? 158 : 586;

        var window = new LoudnessMeter.MainWindow();
        window.ApplyDemoValues();
        if (collapsed) window.SetCollapsed(true);

        if (window.Content is not UIElement root) return;

        window.Content = null;
        window.Close();

        var host = new System.Windows.Controls.Border
        {
            Background = new SolidColorBrush(Color.FromRgb(0x0A, 0x0C, 0x10)),
            Child = root
        };

        host.Measure(new Size(width, height));
        host.Arrange(new Rect(0, 0, width, height));
        host.UpdateLayout();

        var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap(
            (int)width, (int)height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(host);

        var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
        encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));
        using var stream = System.IO.File.Create(path);
        encoder.Save(stream);
    }
}
