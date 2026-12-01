using System;
using System.Globalization;
using System.IO;
using System.Threading.Tasks;
using LoudnessMeter.Audio;
using LoudnessMeter.Dsp;
using LoudnessMeter.UI.Interop;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace LoudnessMeter.UI;

public sealed partial class MainWindow : Window
{
    private const double MaxCompensationDb = 86.0;

    private const double TitleBarHeight = 48;

    // Drawable-area floor, in DIP. The verified layout minimum is ~473 (title bar + all rows at
    // their own minimums); 480 keeps a hair of slack. Below this the cards and toolbar stop
    // fitting, so the frame is clamped rather than allowed to break the layout.
    private const double MinClientWidth = 660;
    private const double MinClientHeight = 480;

    private const double DefaultWidth = 920;
    private const double DefaultHeight = 720;

    /// <summary>Below this width the metric cards move their unit under the number.</summary>
    private const double CompactCardBreakpoint = 744;

    /// <summary>Devices line is abbreviated below this width.</summary>
    private const double CompactDeviceBreakpoint = 820;

    private readonly DispatcherQueueTimer _timer;
    private readonly DispatcherQueueTimer _sizeSaveTimer;
    private LoopbackCapture? _capture;
    private LoudnessAnalyzer? _analyzer;
    private bool _running;
    private bool _collapsed;
    private bool _compactCards;

    private string _deviceFull = "";
    private string _deviceShort = "";
    private int _expandedHeight;                 // drawable height in px before collapsing
    private double _captionOffset;               // caption strip that ResizeClient adds back

    private double _volumeDb;
    private double _volumePercent = 100.0;
    private bool _muted;
    private double _appliedGainDb = double.NaN;

    public MainWindow()
    {
        InitializeComponent();

        Title = "响度计";
        SystemBackdrop = MicaBackdrop();

        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);

        _timer = DispatcherQueue.CreateTimer();
        _timer.Interval = TimeSpan.FromMilliseconds(40);
        _timer.Tick += OnTick;
        _timer.Start();

        _sizeSaveTimer = DispatcherQueue.CreateTimer();
        _sizeSaveTimer.Interval = TimeSpan.FromMilliseconds(500);
        _sizeSaveTimer.IsRepeating = false;
        _sizeSaveTimer.Tick += (_, _) => SaveWindow();

        RootGrid.Loaded += (_, _) => OnRootLoaded();
        RootGrid.SizeChanged += OnRootSizeChanged;
        AppWindow.Changed += OnAppWindowChanged;
        Closed += (_, _) =>
        {
            SaveWindow();
            TearDown();
        };

        ApplyTheme(Settings.ReadTheme());
        ApplyIcon();
    }

    /// <summary>
    /// Stamps the window icon from the copy embedded in the exe, so the taskbar and Alt-Tab
    /// entry still show it when the portable build is a single file with no loose .ico.
    /// </summary>
    private void ApplyIcon()
    {
        try
        {
            string? path = EnsureIconFile();
            if (path is null) return;

            AppWindow.SetIcon(path);

            // Ask the decoder for roughly the size it will be drawn at (18 DIP, scaled by the
            // display), so it picks the matching ICO frame instead of squeezing the 256 px one.
            int target = (int)Math.Round(18 * (RootGrid.XamlRoot?.RasterizationScale ?? 1.0)) + 4;
            var bitmap = new BitmapImage { DecodePixelWidth = target, DecodePixelHeight = target };
            bitmap.UriSource = new Uri(path);

            AppIcon.Source = bitmap;
            AppIcon.Visibility = Visibility.Visible;
        }
        catch
        {
            // A missing icon is cosmetic; never let it block startup.
        }
    }

    private static string? EnsureIconFile()
    {
        try
        {
            using Stream? embedded = typeof(MainWindow).Assembly.GetManifestResourceStream("app.ico");
            if (embedded is null) return null;

            string folder = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LoudnessMeter");
            string path = Path.Combine(folder, "app.ico");

            using var memory = new MemoryStream();
            embedded.CopyTo(memory);
            byte[] bytes = memory.ToArray();

            if (File.Exists(path) && new FileInfo(path).Length == bytes.Length) return path;

            Directory.CreateDirectory(folder);
            File.WriteAllBytes(path, bytes);
            return path;
        }
        catch
        {
            return null;
        }
    }

    private double Scale => RootGrid.XamlRoot?.RasterizationScale ?? 1.0;

    private void OnRootLoaded()
    {
        double scale = Scale;

        (double Width, double Height, double? X, double? Y)? saved = Settings.ReadWindow();
        double width = saved?.Width ?? DefaultWidth;
        double height = saved?.Height ?? DefaultHeight;
        (width, height) = ClampToWorkArea(width, height);

        // With ExtendsContentIntoTitleBar the drawable root is the Win32 client, which is the
        // requested client plus the caption strip. Measure that offset instead of hard-coding it
        // (it is DPI dependent), otherwise every launch would grow the window by one caption.
        AppWindow.ResizeClient(ToPixels(width, height, scale));
        _captionOffset = Math.Max(0, AppWindow.ClientSize.Height / scale - height);

        ApplyClientSize(width, height);

        if (saved is { X: double savedX, Y: double savedY })
            RestorePosition(savedX, savedY);
        else
            CenterOnDisplay();

        IntPtr hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        WindowSizeLimiter.Attach(hwnd,
            (int)Math.Round(MinClientWidth * scale),
            (int)Math.Round(MinClientHeight * scale));

        ApplyTier(RootGrid.ActualWidth, RootGrid.ActualHeight);
        RootGrid.Focus(FocusState.Programmatic);
    }

    /// <summary>
    /// Puts the window back where it was, unless that spot no longer exists — monitors get
    /// unplugged and resolutions change, and restoring blindly can leave the window off-screen.
    /// </summary>
    private void RestorePosition(double savedX, double savedY)
    {
        try
        {
            double scale = Scale;
            SizeInt32 size = AppWindow.Size;

            var origin = new PointInt32(
                (int)Math.Round(savedX * scale),
                (int)Math.Round(savedY * scale));

            DisplayArea? area = DisplayArea.GetFromPoint(origin, DisplayAreaFallback.Nearest);
            if (area is null)
            {
                CenterOnDisplay();
                return;
            }

            RectInt32 work = area.WorkArea;
            RectInt32 window = new(origin.X, origin.Y, size.Width, size.Height);

            int overlapWidth = Math.Min(window.X + window.Width, work.X + work.Width) - Math.Max(window.X, work.X);
            int overlapHeight = Math.Min(window.Y + window.Height, work.Y + work.Height) - Math.Max(window.Y, work.Y);

            // Require a usable grab area: the title bar must be reachable.
            bool reachable = overlapWidth >= Math.Min(160, window.Width) && overlapHeight >= Math.Min(80, window.Height);

            if (reachable)
            {
                AppWindow.Move(origin);
                return;
            }

            CenterOnDisplay();
        }
        catch
        {
            // Placement is a convenience; any failure falls back to the OS default position.
        }
    }

    private void CenterOnDisplay()
    {
        try
        {
            DisplayArea? area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary);
            if (area is null) return;

            SizeInt32 size = AppWindow.Size;
            RectInt32 work = area.WorkArea;

            AppWindow.Move(new PointInt32(
                work.X + Math.Max(0, (work.Width - size.Width) / 2),
                work.Y + Math.Max(0, (work.Height - size.Height) / 2)));
        }
        catch
        {
            // Ignore: the window is already somewhere usable.
        }
    }

    private SizeInt32 ToPixels(double width, double height, double scale) => new(
        (int)Math.Round(width * scale),
        (int)Math.Round(height * scale));

    /// <summary>Resizes so the drawable root ends up exactly <paramref name="width"/> x <paramref name="height"/> DIP.</summary>
    private void ApplyClientSize(double width, double height)
    {
        double scale = Scale;
        AppWindow.ResizeClient(ToPixels(width, height - _captionOffset, scale));
    }

    private (double Width, double Height) ClampToWorkArea(double width, double height)
    {
        width = Math.Max(width, MinClientWidth);
        height = Math.Max(height, MinClientHeight);

        try
        {
            DisplayArea? area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Nearest);
            if (area is not null)
            {
                double scale = Scale;
                double maxWidth = area.WorkArea.Width / scale;
                double maxHeight = area.WorkArea.Height / scale;
                width = Math.Min(width, Math.Max(MinClientWidth, maxWidth));
                height = Math.Min(height, Math.Max(MinClientHeight, maxHeight));
            }
        }
        catch
        {
            // Display enumeration is best-effort; the unclamped size is still usable.
        }

        return (width, height);
    }

    // ---- resize ------------------------------------------------------------

    private void OnAppWindowChanged(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (args.DidSizeChange || args.DidPositionChange) _sizeSaveTimer.Start();
    }

    /// <summary>Remembers size and position, skipping states that must not be restored verbatim.</summary>
    private void SaveWindow()
    {
        try
        {
            if (_collapsed) return;      // only remember the expanded footprint

            // Maximized / full screen geometry is the monitor's, not the user's choice of size.
            if (AppWindow.Presenter is OverlappedPresenter presenter &&
                presenter.State != OverlappedPresenterState.Restored)
            {
                return;
            }

            double scale = Scale;
            SizeInt32 client = AppWindow.ClientSize;
            PointInt32 position = AppWindow.Position;
            if (client.Width <= 0 || client.Height <= 0) return;

            Settings.WriteWindow(
                Math.Round(client.Width / scale),
                Math.Round(client.Height / scale),
                Math.Round(position.X / scale),
                Math.Round(position.Y / scale));
        }
        catch
        {
            // Non-fatal.
        }
    }

    private void OnRootSizeChanged(object sender, SizeChangedEventArgs e) =>
        ApplyTier(e.NewSize.Width, e.NewSize.Height);

    /// <summary>
    /// Degrades the layout in tiers so nothing clips or overlaps as the window shrinks.
    /// Runs on every resize; each branch only touches what actually changed.
    /// </summary>
    private void ApplyTier(double width, double height)
    {
        if (width < 1 || height < 1) return;

        bool compactCards = width < CompactCardBreakpoint;
        if (compactCards != _compactCards)
        {
            _compactCards = compactCards;
            LayoutCards(compactCards);
        }

        // The subtitle is the first thing to go: it carries no live information.
        Visibility subtitle = width >= 620 ? Visibility.Visible : Visibility.Collapsed;
        if (Subtitle.Visibility != subtitle) Subtitle.Visibility = subtitle;

        RenderDeviceText(width);
    }

    /// <summary>
    /// Narrow windows move each card's unit under its number and drop the number a step.
    /// Keeping this horizontal would force the four cards to ~150 px each, where the value
    /// and its unit stop fitting side by side.
    /// </summary>
    private void LayoutCards(bool compact)
    {
        StackPanel[] rows = { RowM, RowS, RowI, RowTp };
        TextBlock[] units = { UnitM, UnitS, UnitI, UnitTp };
        TextBlock[] values = { MomentaryValue, ShortTermValue, IntegratedValue, TruePeakValue };

        foreach (StackPanel row in rows)
            row.Orientation = compact ? Orientation.Vertical : Orientation.Horizontal;

        for (int i = 0; i < units.Length; i++)
        {
            units[i].Margin = compact ? new Thickness(0, 1, 0, 0) : new Thickness(6, 0, 0, 6);
            units[i].VerticalAlignment = compact ? VerticalAlignment.Top : VerticalAlignment.Bottom;
            units[i].FontSize = compact ? 11 : 12;
        }

        foreach (TextBlock value in values)
            value.FontSize = compact ? 28 : 34;

        // The standard-name suffix is the first thing to go when four cards get narrow.
        Visibility spec = compact ? Visibility.Collapsed : Visibility.Visible;
        foreach (TextBlock block in new[] { SpecM, SpecS, SpecI, SpecTp })
            block.Visibility = spec;
    }

    private void RenderDeviceText(double width)
    {
        if (DeviceText is null) return;

        bool compact = width < CompactDeviceBreakpoint;
        string text = compact ? _deviceShort : _deviceFull;

        if (DeviceText.Text != text) DeviceText.Text = text;
        ToolTipService.SetToolTip(DeviceText, string.IsNullOrEmpty(_deviceFull) ? null : _deviceFull);
    }

    private static SystemBackdrop? MicaBackdrop()
    {
        try
        {
            return new MicaBackdrop();
        }
        catch
        {
            return null;
        }
    }

    // ---- theme -------------------------------------------------------------

    private string _themeMode = "system";

    private void ApplyTheme(string mode)
    {
        _themeMode = mode;

        ElementTheme theme = mode switch
        {
            "light" => ElementTheme.Light,
            "dark" => ElementTheme.Dark,
            _ => ElementTheme.Default
        };

        RootGrid.RequestedTheme = theme;

        if (ThemeButton is not null)
        {
            ThemeButton.Content = mode switch
            {
                "light" => "浅色",
                "dark" => "深色",
                _ => "跟随系统"
            };
        }

        if (ThemeSystemItem is not null)
        {
            ThemeSystemItem.IsChecked = mode == "system";
            ThemeLightItem.IsChecked = mode == "light";
            ThemeDarkItem.IsChecked = mode == "dark";
        }
    }

    private void ThemeItem_Click(object sender, RoutedEventArgs e)
    {
        if (ReferenceEquals(sender, ThemeLightItem)) ApplyTheme("light");
        else if (ReferenceEquals(sender, ThemeDarkItem)) ApplyTheme("dark");
        else ApplyTheme("system");

        Settings.WriteTheme(_themeMode);
    }

    // ---- actions -----------------------------------------------------------

    private void StartButton_Click(object sender, RoutedEventArgs e)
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
            StartButton.Content = "停止";
            StatusText.Text = "测量中";
            StatusDot.Fill = Resource("StatusActiveBrush");
            _deviceShort = $"{capture.SampleRate / 1000.0:0.#} kHz · {capture.Channels} ch";
            _deviceFull = $"{capture.SampleRate / 1000.0:0.#} kHz · {capture.Channels} 声道 · {capture.BitsPerSample} bit 环回";
            RenderDeviceText(RootGrid.ActualWidth);
            Graph.Clear();
        }
        catch (Exception ex)
        {
            TearDown();
            SetIdle("启动失败");
            _ = ShowErrorAsync(ex.Message);
        }
    }

    private async Task ShowErrorAsync(string message)
    {
        try
        {
            var dialog = new ContentDialog
            {
                Title = "无法开始采集系统声音",
                Content = message + "\n\n请确认系统有可用的播放设备，并且没有被独占模式占用。",
                CloseButtonText = "知道了",
                XamlRoot = RootGrid.XamlRoot
            };
            await dialog.ShowAsync();
        }
        catch
        {
            // Ignore: the status line already reports the failure.
        }
    }

    private void ResetButton_Click(object sender, RoutedEventArgs e)
    {
        _analyzer?.Reset();
        Graph.Clear();
        Meter.SetValue(double.NegativeInfinity);
        MomentaryValue.Text = "—";
        ShortTermValue.Text = "—";
        IntegratedValue.Text = "—";
        TruePeakValue.Text = "—";
        ResetZoneColours();
    }

    private void TopmostToggle_Click(object sender, RoutedEventArgs e)
    {
        if (AppWindow.Presenter is OverlappedPresenter presenter)
            presenter.IsAlwaysOnTop = TopmostToggle.IsChecked == true;
    }

    private void CollapseButton_Click(object sender, RoutedEventArgs e)
    {
        // A maximized window has no meaningful client size to preserve, so restore first.
        if (AppWindow.Presenter is OverlappedPresenter presenter &&
            presenter.State == OverlappedPresenterState.Maximized)
        {
            presenter.Restore();
        }

        if (!_collapsed) _expandedHeight = AppWindow.ClientSize.Height;

        SetCollapsed(!_collapsed);
        ResizeToContent();
    }

    private void SetCollapsed(bool collapsed)
    {
        _collapsed = collapsed;
        GraphCard.Visibility = collapsed ? Visibility.Collapsed : Visibility.Visible;
        MeterCard.Visibility = collapsed ? Visibility.Collapsed : Visibility.Visible;
        CollapseButton.Content = collapsed ? "展开" : "收起";
    }

    /// <summary>
    /// Collapsed height comes from measuring the content, so it stays exact across DPI and
    /// font changes. Width is whatever the user had — collapsing must not resize sideways.
    /// </summary>
    private void ResizeToContent()
    {
        double scale = Scale;

        double currentWidth = AppWindow.ClientSize.Width / scale;
        double width = Math.Max(currentWidth, MinClientWidth);

        double height;
        if (_collapsed)
        {
            // Measure against the real width so the collapsed window is exactly as tall as it needs.
            ContentGrid.Measure(new Windows.Foundation.Size(width, double.PositiveInfinity));
            height = TitleBarHeight + ContentGrid.DesiredSize.Height;
        }
        else
        {
            height = _expandedHeight > 0 ? _expandedHeight / scale : DefaultHeight;
        }

        height = Math.Max(height, _collapsed ? 120 : MinClientHeight);

        // The drag floor has to move before the resize: Windows clamps SetWindowPos against the
        // previous WM_GETMINMAXINFO answer, so shrinking first and raising the floor afterwards
        // would leave the window stuck at the taller size.
        WindowSizeLimiter.SetMinimum(
            (int)Math.Round(MinClientWidth * scale),
            (int)Math.Round(height * scale));

        ApplyClientSize(width, height);
    }

    // ---- live loop ---------------------------------------------------------

    private void OnTick(DispatcherQueueTimer sender, object args)
    {
        if (_analyzer is null) return;

        RefreshVolume();
        ApplyCompensation();

        LoudnessAnalyzer.Snapshot s = _analyzer.GetSnapshot();

        MomentaryValue.Text = Format(s.Momentary);
        ShortTermValue.Text = Format(s.ShortTerm);
        IntegratedValue.Text = Format(s.Integrated);
        TruePeakValue.Text = Format(s.TruePeakDb, sign: true);

        ApplyZone(MomentaryValue, ZoneForLufs(s.Momentary));
        ApplyZone(ShortTermValue, ZoneForLufs(s.ShortTerm));
        ApplyZone(IntegratedValue, ZoneForLufs(s.Integrated));
        ApplyZone(TruePeakValue, ZoneForPeak(s.TruePeakDb));

        Meter.SetValue(s.Momentary);
        Graph.Push(s.Momentary, s.ShortTerm);

        ElapsedText.Text = "已测量 " + TimeSpan.FromSeconds(s.Seconds).ToString(@"hh\:mm\:ss", CultureInfo.InvariantCulture);

        if (!_running) return;

        if (_muted || _volumeDb <= -60)
            StatusText.Text = "系统静音，无法测量";
        else if (_volumeDb <= -44)
            StatusText.Text = "音量过低，建议调高";
        else if (s.Momentary < -60)
            StatusText.Text = "等待音频信号…";
        else
            StatusText.Text = "测量中";
    }

    private void RefreshVolume()
    {
        if (_capture is null) return;
        _volumeDb = _capture.VolumeDb;
        _volumePercent = _capture.VolumeScalar * 100.0;
        _muted = _capture.IsMuted;
    }

    /// <summary>
    /// Cancels the endpoint's volume attenuation so the reading describes the content, not
    /// the speaker level. Always on: the loopback tap sits after the volume stage, so without
    /// this every measurement would track the slider.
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

        double gainDb = Math.Clamp(-_volumeDb, 0.0, MaxCompensationDb);

        if (double.IsNaN(_appliedGainDb) || Math.Abs(gainDb - _appliedGainDb) > 0.05)
        {
            _analyzer?.MarkDiscontinuity();
            _appliedGainDb = gainDb;
            _capture.SetInputGain(Math.Pow(10.0, gainDb / 20.0));
        }

        if (_muted || _volumeDb <= -60)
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

    // ---- value colouring ---------------------------------------------------

    private const string NeutralStyle = "MetricValueNeutralStyle";

    /// <summary>Same zones as the bar: green below -14, amber to -9, red above.</summary>
    private static string ZoneForLufs(double lufs)
    {
        if (double.IsNaN(lufs) || double.IsInfinity(lufs) || lufs < -99) return NeutralStyle;
        if (lufs >= -9.0) return "MetricValueHotStyle";
        if (lufs >= -14.0) return "MetricValueWarnStyle";
        return "MetricValueGoodStyle";
    }

    /// <summary>True peak is judged against delivery limits, not the LUFS zones.</summary>
    private static string ZoneForPeak(double dbtp)
    {
        if (double.IsNaN(dbtp) || double.IsInfinity(dbtp) || dbtp < -99) return NeutralStyle;
        if (dbtp > 0.0) return "MetricValueHotStyle";
        if (dbtp > -1.0) return "MetricValueWarnStyle";
        return "MetricValueGoodStyle";
    }

    private static void ApplyZone(TextBlock value, string styleKey)
    {
        if (Equals(value.Tag, styleKey)) return;
        value.Tag = styleKey;

        if (Application.Current.Resources.TryGetValue(styleKey, out object? style) && style is Style s)
            value.Style = s;
    }

    private void ResetZoneColours()
    {
        ApplyZone(MomentaryValue, NeutralStyle);
        ApplyZone(ShortTermValue, NeutralStyle);
        ApplyZone(IntegratedValue, NeutralStyle);
        ApplyZone(TruePeakValue, NeutralStyle);
    }

    private void SetIdle(string status)
    {
        _running = false;
        StartButton.Content = "开始测量";
        StatusText.Text = status;
        StatusDot.Fill = Resource("StatusIdleBrush");
        _deviceFull = "";
        _deviceShort = "";
        DeviceText.Text = "";
        VolumeText.Text = "";
        MomentaryValue.Text = "—";
        ShortTermValue.Text = "—";
        Meter.SetValue(double.NegativeInfinity);
        ResetZoneColours();
    }

    private void TearDown()
    {
        _running = false;
        try { _capture?.Dispose(); } catch { /* ignore */ }
        _capture = null;
        _analyzer = null;
        if (StartButton is not null) StartButton.Content = "开始测量";
        if (StatusDot is not null) StatusDot.Fill = Resource("StatusIdleBrush");
    }

    private static Brush? Resource(string key) => Application.Current.Resources.TryGetValue(key, out object? value)
        ? value as Brush
        : null;

    // ---- offscreen rendering (design verification) -------------------------

    public void ApplyDemoValues()
    {

        var random = new Random(20260101);
        double m = -18.0;

        for (int i = 0; i < 900; i++)
        {
            m += (random.NextDouble() - 0.48) * 2.4;
            m = Math.Clamp(m, -34.0, -8.5);
            Graph.Push(m, m - 1.4);
        }

        MomentaryValue.Text = "-15.2";
        ShortTermValue.Text = "-16.8";
        IntegratedValue.Text = "-17.4";
        TruePeakValue.Text = "-0.3";
        ApplyZone(MomentaryValue, ZoneForLufs(-15.2));
        ApplyZone(ShortTermValue, ZoneForLufs(-16.8));
        ApplyZone(IntegratedValue, ZoneForLufs(-17.4));
        ApplyZone(TruePeakValue, ZoneForPeak(-0.3));
        Meter.SetValue(-15.2);
        StatusText.Text = "测量中";
        StatusDot.Fill = Resource("StatusActiveBrush");
        _deviceShort = "48 kHz · 2 ch";
        _deviceFull = "48 kHz · 2 声道 · 32 bit 环回";
        RenderDeviceText(RootGrid.ActualWidth);
        ElapsedText.Text = "已测量 00:02:47";
        VolumeText.Text = "音量 10% · 已补偿 +20.0 dB";
        StartButton.Content = "停止";
    }

    /// <summary>
    /// Diagnostic: toggles 置顶 on and off through the real control path and records both the
    /// state flags and a screenshot after each step, so "the switch will not turn off" is a
    /// pixel comparison rather than an impression.
    /// </summary>
    public static async Task RunTopmostProbeAsync(string path)
    {
        var window = new MainWindow();
        window.Activate();
        await Task.Delay(700);

        IntPtr hwnd = WinRT.Interop.WindowNative.GetWindowHandle(window);
        var log = new System.Text.StringBuilder();

        static bool Topmost(MainWindow w) => w.AppWindow.Presenter is OverlappedPresenter p && p.IsAlwaysOnTop;

        void Sample(string label) => log.AppendLine(
            $"{label,-10} checked={window.TopmostToggle.IsChecked,-5} presenter={Topmost(window),-5} " +
            $"exStyle={WindowSizeLimiter.IsTopmost(hwnd)}");

        Sample("start");
        await SaveRootAsync(window, path + ".0.png");

        var peer = new Microsoft.UI.Xaml.Automation.Peers.ToggleButtonAutomationPeer(window.TopmostToggle);
        var toggle = (Microsoft.UI.Xaml.Automation.Provider.IToggleProvider)peer;

        toggle.Toggle();
        await Task.Delay(400);
        Sample("toggle 1");
        await SaveRootAsync(window, path + ".1.png");

        toggle.Toggle();
        await Task.Delay(400);
        Sample("toggle 2");
        await SaveRootAsync(window, path + ".2.png");

        File.WriteAllText(path, log.ToString());
        window.Close();
        Application.Current.Exit();
    }

    private static async Task SaveRootAsync(MainWindow window, string path)
    {
        try
        {
            var root = (FrameworkElement)window.Content;
            var bitmap = new RenderTargetBitmap();
            await bitmap.RenderAsync(root);

            IBuffer buffer = await bitmap.GetPixelsAsync();
            byte[] pixels = new byte[buffer.Length];
            using (DataReader reader = DataReader.FromBuffer(buffer))
            {
                reader.ReadBytes(pixels);
            }

            using var stream = new InMemoryRandomAccessStream();
            BitmapEncoder encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
            encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
                (uint)bitmap.PixelWidth, (uint)bitmap.PixelHeight, 96, 96, pixels);
            await encoder.FlushAsync();

            stream.Seek(0);
            using var file = File.Create(path);
            await stream.AsStreamForRead().CopyToAsync(file);
            await file.FlushAsync();
        }
        catch
        {
            // Diagnostic only.
        }
    }

    /// <summary>Diagnostic: reports the placement the window actually ended up with.</summary>
    public static async Task ReportPlacementAsync(string path)
    {
        var window = new MainWindow();
        window.Activate();
        await Task.Delay(700);

        double scale = window.Scale;
        SizeInt32 client = window.AppWindow.ClientSize;
        PointInt32 position = window.AppWindow.Position;

        File.WriteAllText(path,
            $"client {client.Width / scale:0}x{client.Height / scale:0} " +
            $"pos {position.X / scale:0},{position.Y / scale:0} scale {scale:0.##}");

        window.Close();
        Application.Current.Exit();
    }

    public static async Task RenderShotAsync(string path, bool dark, bool collapsed, bool live = false,
        int width = 920, int height = 720, string? forceState = null)
    {
        var window = new MainWindow();
        window.ApplyTheme(dark ? "dark" : "light");

        // Mica is a composition backdrop and is not captured by RenderTargetBitmap,
        // so paint an equivalent base tone for the screenshot only.
        window.RootGrid.Background = new SolidColorBrush(dark
            ? Windows.UI.Color.FromArgb(255, 0x20, 0x20, 0x20)
            : Windows.UI.Color.FromArgb(255, 0xF3, 0xF3, 0xF3));

        window.Activate();
        await Task.Delay(300);

        double scale = window.Scale;
        window.AppWindow.ResizeClient(window.ToPixels(width, height, scale));
        window._captionOffset = Math.Max(0, window.AppWindow.ClientSize.Height / scale - height);
        window.ApplyClientSize(width, height);
        await Task.Delay(300);

        if (collapsed)
        {
            window.SetCollapsed(true);
            window.ResizeToContent();
            await Task.Delay(200);
        }

        if (forceState is not null)
        {
            VisualStateManager.GoToState(window.TopmostToggle, forceState, false);
            await Task.Delay(120);
        }

        if (live)
        {
            window.StartMeasuring();
            _ = Task.Run(() =>
            {
                System.Threading.Thread.Sleep(1200);
                LoudnessMeter.VolumeProbe.PlayTone(-24.0, 5.0);
            });
            await Task.Delay(6200);
        }
        else
        {
            window.ApplyDemoValues();
            await Task.Delay(900);
        }

        var root = (FrameworkElement)window.Content;
        var bitmap = new RenderTargetBitmap();
        await bitmap.RenderAsync(root);

        IBuffer buffer = await bitmap.GetPixelsAsync();
        byte[] pixels = new byte[buffer.Length];
        using (DataReader reader = DataReader.FromBuffer(buffer))
        {
            reader.ReadBytes(pixels);
        }

        using var stream = new InMemoryRandomAccessStream();
        BitmapEncoder encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
            (uint)bitmap.PixelWidth, (uint)bitmap.PixelHeight, 96, 96, pixels);
        await encoder.FlushAsync();

        stream.Seek(0);
        using var file = File.Create(path);
        await stream.AsStreamForRead().CopyToAsync(file);
        await file.FlushAsync();

        // Geometry audit: RenderTargetBitmap renders the element, which can exceed the window
        // when the layout overflows. Without these numbers a screenshot can look fine while
        // the bottom of the UI is actually clipped on screen.
        try
        {
            SizeInt32 client = window.AppWindow.ClientSize;
            IntPtr hwnd = WinRT.Interop.WindowNative.GetWindowHandle(window);
            (int win32ClientW, int win32ClientH) = WindowSizeLimiter.GetClientSize(hwnd);
            string audit = string.Join(Environment.NewLine,
                $"requested   {width} x {height} (DIP)",
                $"client      {client.Width / scale:0.#} x {client.Height / scale:0.#} (DIP)",
                $"win32client {win32ClientW / scale:0.#} x {win32ClientH / scale:0.#} (DIP)",
                $"root        {window.RootGrid.ActualWidth:0.#} x {window.RootGrid.ActualHeight:0.#} (DIP)",
                $"content     {window.ContentGrid.DesiredSize.Width:0.#} x {window.ContentGrid.DesiredSize.Height:0.#} (desired)",
                $"contentActual {window.ContentGrid.ActualWidth:0.#} x {window.ContentGrid.ActualHeight:0.#} (actual)",
                $"rows        {string.Join(" / ", System.Linq.Enumerable.Select(window.ContentGrid.RowDefinitions, r => r.ActualHeight.ToString("0.#", CultureInfo.InvariantCulture)))}",
                $"bitmap      {bitmap.PixelWidth} x {bitmap.PixelHeight} (px) @ scale {scale:0.##}",
                $"compact     {window._compactCards}");
            File.WriteAllText(path + ".txt", audit);
        }
        catch
        {
            // Audit is diagnostic only.
        }

        window.Close();
        Application.Current.Exit();
    }
}
