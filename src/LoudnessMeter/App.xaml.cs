using System;
using System.IO;
using System.Linq;
using System.Windows;

namespace LoudnessMeter;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        if (HasArg(e.Args, "--selftest"))
        {
            SelfTest.Run();
            Shutdown(0);
            return;
        }

        int measure = Array.FindIndex(e.Args, a => string.Equals(a, "--measure", StringComparison.OrdinalIgnoreCase));
        if (measure >= 0 && measure + 1 < e.Args.Length)
        {
            FileMeasure.Run(e.Args[measure + 1]);
            Shutdown(0);
            return;
        }

        if (HasArg(e.Args, "--stability"))
        {
            VolumeProbe.RunStability();
            Shutdown(0);
            return;
        }

        if (HasArg(e.Args, "--ramp"))
        {
            VolumeProbe.RunRamp();
            Shutdown(0);
            return;
        }

        if (HasArg(e.Args, "--devices"))
        {
            VolumeProbe.RunDevices();
            Shutdown(0);
            return;
        }

        if (HasArg(e.Args, "--voltest"))
        {
            VolumeProbe.Run();
            Shutdown(0);
            return;
        }

        int shot = Array.FindIndex(e.Args, a => string.Equals(a, "--shot", StringComparison.OrdinalIgnoreCase));
        if (shot >= 0)
        {
            string path = shot + 1 < e.Args.Length
                ? e.Args[shot + 1]
                : Path.Combine(Path.GetTempPath(), "loudnessmeter-ui.png");
            bool collapsed = HasArg(e.Args, "--collapsed");
            LoudnessMeter.MainWindow.RenderShot(path, collapsed);
            Shutdown(0);
            return;
        }

        int smoke = Array.FindIndex(e.Args, a => string.Equals(a, "--smoke", StringComparison.OrdinalIgnoreCase));
        if (smoke >= 0)
        {
            string path = smoke + 1 < e.Args.Length
                ? e.Args[smoke + 1]
                : Path.Combine(Path.GetTempPath(), "loudnessmeter-live.png");

            var window = new LoudnessMeter.MainWindow();
            window.Show();
            window.StartMeasuring();

            System.Threading.Tasks.Task.Run(() =>
            {
                System.Threading.Thread.Sleep(1200);
                VolumeProbe.PlayTone(-24.0, 5.0);
            });

            var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(6500) };
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                window.CaptureWindowTo(path);
                window.Close();
                Shutdown(0);
            };
            timer.Start();
            return;
        }

        base.OnStartup(e);
    }

    private static bool HasArg(string[] args, string name)
        => args.Any(a => string.Equals(a, name, StringComparison.OrdinalIgnoreCase));
}
