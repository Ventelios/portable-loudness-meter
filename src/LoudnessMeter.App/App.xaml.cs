using System;
using System.IO;
using System.Linq;
using Microsoft.UI.Xaml;

namespace LoudnessMeter.UI;

public partial class App : Application
{
    private Window? _window;

    public App()
    {
        InitializeComponent();
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        string[] argv = Environment.GetCommandLineArgs();

        if (Has(argv, "--selftest"))
        {
            LoudnessMeter.SelfTest.Run();
            Exit();
            return;
        }

        if (Has(argv, "--voltest"))
        {
            LoudnessMeter.VolumeProbe.Run();
            Exit();
            return;
        }

        if (Has(argv, "--devices"))
        {
            LoudnessMeter.VolumeProbe.RunDevices();
            Exit();
            return;
        }

        if (Has(argv, "--ramp"))
        {
            LoudnessMeter.VolumeProbe.RunRamp();
            Exit();
            return;
        }

        if (Has(argv, "--stability"))
        {
            LoudnessMeter.VolumeProbe.RunStability();
            Exit();
            return;
        }

        int measure = Array.FindIndex(argv, a => a.Equals("--measure", StringComparison.OrdinalIgnoreCase));
        if (measure >= 0 && measure + 1 < argv.Length)
        {
            LoudnessMeter.FileMeasure.Run(argv[measure + 1]);
            Exit();
            return;
        }

        if (Has(argv, "--topmost-test"))
        {
            _ = MainWindow.RunTopmostProbeAsync(Path.Combine(Path.GetTempPath(), "loudnessmeter-topmost.txt"));
            return;
        }

        if (Has(argv, "--where"))
        {
            _ = MainWindow.ReportPlacementAsync(Path.Combine(Path.GetTempPath(), "loudnessmeter-where.txt"));
            return;
        }

        int shot = Array.FindIndex(argv, a => a.Equals("--shot", StringComparison.OrdinalIgnoreCase));
        if (shot >= 0)
        {
            string path = shot + 1 < argv.Length
                ? argv[shot + 1]
                : Path.Combine(Path.GetTempPath(), "loudnessmeter-ui.png");

            bool dark = Has(argv, "--dark");
            bool collapsed = Has(argv, "--collapsed");
            bool live = Has(argv, "--live");

            int width = 920;
            int height = 720;
            int size = Array.FindIndex(argv, a => a.Equals("--size", StringComparison.OrdinalIgnoreCase));
            if (size >= 0 && size + 1 < argv.Length)
            {
                string[] parts = argv[size + 1].Split('x');
                if (parts.Length == 2 && int.TryParse(parts[0], out int w) && int.TryParse(parts[1], out int h))
                {
                    width = w;
                    height = h;
                }
            }

            string? state = null;
            if (Has(argv, "--hover")) state = "PointerOver";
            else if (Has(argv, "--press")) state = "Pressed";

            _ = MainWindow.RenderShotAsync(path, dark, collapsed, live, width, height, state);
            return;
        }

        _window = new MainWindow();
        _window.Activate();
    }

    private static bool Has(string[] args, string name)
        => args.Any(a => a.Equals(name, StringComparison.OrdinalIgnoreCase));
}
