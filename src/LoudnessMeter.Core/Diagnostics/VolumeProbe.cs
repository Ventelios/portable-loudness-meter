using System;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using LoudnessMeter.Audio;
using LoudnessMeter.Dsp;

namespace LoudnessMeter;

/// <summary>
/// Empirical characterisation of the endpoint volume path.
/// Sweeps tone frequency against system volume to expose any level-dependent or
/// frequency-dependent processing between the loopback tap and the speakers.
/// </summary>
public static class VolumeProbe
{
    private const int Ch = 2;
    private const double ToneDb = -30.0;
    private const double ToneSeconds = 0.9;
    private const double MaxCompensationDb = 50.0;

    [DllImport("winmm.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool PlaySound(string? sound, IntPtr module, uint flags);

    private const uint SND_FILENAME = 0x00020000;
    private const uint SND_SYNC = 0x0000;
    private const uint SND_NODEFAULT = 0x0002;

    private static readonly double[] Frequencies = { 63, 125, 500, 1000, 4000, 10000 };
    private static readonly double[] Volumes = { 1.0, 0.5, 0.25 };
    private static readonly double[] FineVolumes = { 1.0, 0.6, 0.25, 0.08, 0.04, 0.02, 0.01 };

    /// <summary>
    /// Reproduces the user-facing scenario: a steady tone plays while the system volume is
    /// moved twice. With working compensation the numbers must not budge.
    /// </summary>
    public static void RunStability()
    {
        var sb = new StringBuilder();
        var devices = LoudnessMeter.Interop.AudioDeviceList.GetRenderEndpoints();
        if (devices.Count == 0)
        {
            File.WriteAllText(Path.Combine(Path.GetTempPath(), "loudnessmeter-stability.txt"), "no render endpoint");
            return;
        }

        var device = devices[0];
        sb.AppendLine("volume-change stability of the compensated reading");
        sb.AppendLine(device.Name);

        LoudnessAnalyzer? analyzer = null;
        using var capture = new LoopbackCapture(device.Id, (buffer, frames) => analyzer?.Process(buffer, frames));
        analyzer = new LoudnessAnalyzer(capture.SampleRate, capture.Channels);
        using var player = new ToneRenderer(device.Id);

        double original = capture.VolumeScalar;
        capture.SetVolumeScalar(1.0);
        capture.SetInputGain(1.0);
        Thread.Sleep(400);
        capture.Start();
        analyzer.Reset();

        var clock = System.Diagnostics.Stopwatch.StartNew();
        double appliedGainDb = 0.0;
        var rows = new System.Collections.Generic.List<(long T, double M, double S, double I, double Gain)>();

        var feeder = new Thread(() =>
        {
            try
            {
                while (clock.ElapsedMilliseconds < 17000)
                {
                    player.Stream(1000.0, Math.Pow(10.0, ToneDb / 20.0), 0.2);
                    Thread.Sleep(15);
                }
            }
            catch { /* ignore */ }
        }) { IsBackground = true };
        feeder.Start();

        while (clock.ElapsedMilliseconds < 16000)
        {
            long t = clock.ElapsedMilliseconds;

            if (t >= 5000 && t < 5040) capture.SetVolumeScalar(0.4);
            if (t >= 10000 && t < 10040) capture.SetVolumeScalar(1.0);

            double db = capture.VolumeDb;
            double gainDb = Math.Clamp(-db, 0.0, MaxCompensationDb);

            if (Math.Abs(gainDb - appliedGainDb) > 0.05)
            {
                analyzer.MarkDiscontinuity();
                capture.SetInputGain(Math.Pow(10.0, gainDb / 20.0));
                appliedGainDb = gainDb;
            }

            var snap = analyzer.GetSnapshot();
            rows.Add((t, snap.Momentary, snap.ShortTerm, snap.Integrated, appliedGainDb));

            Thread.Sleep(40);
        }

        capture.SetVolumeScalar(original);
        capture.Stop();
        Thread.Sleep(150);

        sb.AppendLine();
        sb.AppendLine($"{"t(s)",7}{"gain",9}{"M",10}{"S",10}{"I",10}");

        long lastPrinted = -1000;
        foreach (var r in rows)
        {
            if (r.T - lastPrinted >= 1000)
            {
                sb.AppendLine(string.Format(CultureInfo.InvariantCulture,
                    "{0,7:0.0}{1,9:0.0}{2,10:0.0}{3,10:0.0}{4,10:0.0}",
                    r.T / 1000.0, r.Gain, r.M, r.S, r.I));
                lastPrinted = r.T;
            }
        }

        // Stable windows: away from the two volume jumps and the 3 s short-term window they disturb.
        var stable = new System.Collections.Generic.List<(long T, double M, double S, double I, double Gain)>();
        foreach (var r in rows)
        {
            bool nearChange = (r.T > 4000 && r.T < 7000) || (r.T > 9000 && r.T < 12000);
            if (!nearChange && r.T > 3000) stable.Add(r);
        }

        sb.AppendLine();
        sb.AppendLine($"stable windows: {stable.Count} samples");
        if (stable.Count > 0)
        {
            double mMin = double.MaxValue, mMax = double.MinValue;
            double iMin = double.MaxValue, iMax = double.MinValue;

            foreach (var r in stable)
            {
                if (r.M > -99)
                {
                    mMin = Math.Min(mMin, r.M);
                    mMax = Math.Max(mMax, r.M);
                }

                if (!double.IsInfinity(r.I) && r.I > -99)
                {
                    iMin = Math.Min(iMin, r.I);
                    iMax = Math.Max(iMax, r.I);
                }
            }

            sb.AppendLine(string.Format(CultureInfo.InvariantCulture, "M spread  {0,6:0.00} dB   ({1:0.0} .. {2:0.0})", mMax - mMin, mMin, mMax));
            sb.AppendLine(string.Format(CultureInfo.InvariantCulture, "I spread  {0,6:0.00} LU   ({1:0.0} .. {2:0.0})", iMax - iMin, iMin, iMax));
        }

        File.WriteAllText(Path.Combine(Path.GetTempPath(), "loudnessmeter-stability.txt"), sb.ToString());
    }

    /// <summary>
    /// Measures how long the endpoint takes to actually apply a volume change.
    /// Streams a continuous tone, drops the volume mid-flight, and logs the level over time.
    /// </summary>
    public static void RunRamp()
    {
        var sb = new StringBuilder();
        var devices = LoudnessMeter.Interop.AudioDeviceList.GetRenderEndpoints();
        if (devices.Count == 0)
        {
            File.WriteAllText(Path.Combine(Path.GetTempPath(), "loudnessmeter-ramp.txt"), "no render endpoint");
            return;
        }

        var device = devices[0];
        sb.AppendLine("volume change latency / ramp");
        sb.AppendLine(device.Name);
        sb.AppendLine();

        LoudnessAnalyzer? analyzer = null;
        using var capture = new LoopbackCapture(device.Id, (buffer, frames) => analyzer?.Process(buffer, frames));
        analyzer = new LoudnessAnalyzer(capture.SampleRate, capture.Channels);
        using var player = new ToneRenderer(device.Id);

        double original = capture.VolumeScalar;
        capture.SetVolumeScalar(1.0);
        capture.SetInputGain(1.0);
        Thread.Sleep(500);

        capture.Start();
        analyzer.Reset();

        var samples = new System.Collections.Generic.List<(long T, double Level, double Reported)>();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        bool changed = false;
        long changeAt = 2500;
        int tick = 0;

        var feeder = new Thread(() =>
        {
            try
            {
                while (clock.ElapsedMilliseconds < 7200)
                {
                    player.Stream(1000.0, Math.Pow(10.0, ToneDb / 20.0), 0.2);
                    Thread.Sleep(15);
                }
            }
            catch { /* ignore */ }
        }) { IsBackground = true };
        feeder.Start();

        while (clock.ElapsedMilliseconds < 7000)
        {
            long t = clock.ElapsedMilliseconds;

            if (!changed && t >= changeAt)
            {
                capture.SetVolumeScalar(0.25);
                changed = true;
                changeAt = t;
            }

            double level = analyzer.GetSnapshot().SamplePeakDb;
            double reported = capture.VolumeDb;
            analyzer.Reset();

            if (t > changeAt - 700) samples.Add((t - changeAt, level, reported));

            if (++tick % 2 == 0) Thread.Sleep(50);
            else Thread.Sleep(10);
        }

        capture.SetVolumeScalar(original);
        capture.Stop();
        Thread.Sleep(200);

        sb.AppendLine($"{"t(ms)",8}{"level",10}{"reported dB",14}");
        foreach (var s in samples)
        {
            sb.AppendLine(string.Format(CultureInfo.InvariantCulture,
                "{0,8}{1,10:0.00}{2,14:0.0}", s.T, s.Level, s.Reported));
        }

        double baseline = 0;
        int n = 0;
        foreach (var s in samples)
        {
            if (s.T < -200) { baseline += s.Level; n++; }
        }

        if (n > 0) baseline /= n;

        double final = 0;
        int nf = 0;
        foreach (var s in samples)
        {
            if (s.T > 3000) { final += s.Level; nf++; }
        }

        if (nf > 0) final /= nf;

        long firstDrop = long.MaxValue;
        foreach (var s in samples)
        {
            if (s.T >= 0 && s.Level < baseline - 1.0) { firstDrop = s.T; break; }
        }

        long settle = long.MaxValue;
        if (firstDrop != long.MaxValue)
        {
            for (int i = 0; i < samples.Count; i++)
            {
                if (samples[i].T < firstDrop) continue;
                bool stable = true;
                for (int j = i; j < samples.Count; j++)
                {
                    if (Math.Abs(samples[j].Level - final) > 0.4) { stable = false; break; }
                }

                if (stable) { settle = samples[i].T; break; }
            }
        }

        sb.AppendLine();
        sb.AppendLine(string.Format(CultureInfo.InvariantCulture, "baseline {0:0.00} dB, final {1:0.00} dB", baseline, final));
        sb.AppendLine(firstDrop == long.MaxValue ? "no drop detected" : $"first drop at {firstDrop} ms");
        sb.AppendLine(settle == long.MaxValue ? "never settled" : $"settled at {settle} ms  => ramp {settle} ms" );

        File.WriteAllText(Path.Combine(Path.GetTempPath(), "loudnessmeter-ramp.txt"), sb.ToString());
    }

    /// <summary>
    /// Tests every active render endpoint independently by rendering a tone straight into it.
    /// The system default device is never changed.
    /// </summary>
    public static void RunDevices()
    {
        var sb = new StringBuilder();
        sb.AppendLine("per-device volume behaviour (tone rendered directly into each endpoint)");
        sb.AppendLine($"tone {ToneDb:0.0} dBFS");
        sb.AppendLine();

        var devices = LoudnessMeter.Interop.AudioDeviceList.GetRenderEndpoints();
        sb.AppendLine($"found {devices.Count} active render endpoint(s)");

        foreach (var device in devices)
        {
            sb.AppendLine();
            sb.AppendLine(new string('=', 80));
            sb.AppendLine(device.Name);

            try
            {
                LoudnessAnalyzer? analyzer = null;
                using var capture = new LoopbackCapture(device.Id, (buffer, frames) => analyzer?.Process(buffer, frames));
                analyzer = new LoudnessAnalyzer(capture.SampleRate, capture.Channels);
                using var player = new ToneRenderer(device.Id);

                sb.AppendLine($"  {capture.SampleRate} Hz / {capture.Channels} ch / {capture.BitsPerSample} bit");
                sb.AppendLine($"  {"freq",7}{"vol",7}{"reported dB",13}{"raw",9}{"compensated",13}{"error",9}");

                capture.Start();
                double original = capture.VolumeScalar;

                try
                {
                    foreach (double frequency in new[] { 1000.0, 100.0 })
                    {
                        foreach (double v in new[] { 1.0, 0.5, 0.25 })
                        {
                            capture.SetVolumeScalar(v);
                            Thread.Sleep(320);

                            double db = capture.VolumeDb;
                            double raw = MeasureRendered(capture, analyzer, player, frequency, 1.0);
                            double comp = MeasureRendered(capture, analyzer, player, frequency, Math.Pow(10.0, -db / 20.0));

                            sb.AppendLine(string.Format(CultureInfo.InvariantCulture,
                                "  {0,6:0}{1,7:0%}{2,13:0.0}{3,9:0.00}{4,13:0.00}{5,9:0.00}",
                                frequency, v, db, raw, comp, comp - ToneDb));
                        }
                    }
                }
                finally
                {
                    capture.SetVolumeScalar(original);
                    capture.Stop();
                }
            }
            catch (Exception ex)
            {
                sb.AppendLine("  unavailable: " + ex.Message);
            }
        }

        File.WriteAllText(Path.Combine(Path.GetTempPath(), "loudnessmeter-devices.txt"), sb.ToString());
    }

    private static double MeasureRendered(LoopbackCapture capture, LoudnessAnalyzer analyzer, ToneRenderer player,
        double frequency, double gain)
    {
        capture.SetInputGain(gain);
        Thread.Sleep(80);
        analyzer.Reset();

        player.Play(frequency, Math.Pow(10.0, ToneDb / 20.0), 0.7);
        Thread.Sleep(150);

        return analyzer.GetSnapshot().SamplePeakDb;
    }

    public static void PlayTone(double db, double seconds)
    {
        string wav = Path.Combine(Path.GetTempPath(), "loudnessmeter-tone.wav");
        WriteWav(wav, 1000.0, db, seconds);
        try
        {
            PlaySound(wav, IntPtr.Zero, SND_FILENAME | SND_SYNC | SND_NODEFAULT);
        }
        finally
        {
            try { File.Delete(wav); } catch { /* ignore */ }
        }
    }

    public static void Run()
    {
        var sb = new StringBuilder();
        sb.AppendLine("endpoint volume characterisation");
        sb.AppendLine("tone " + ToneDb.ToString("0.0", CultureInfo.InvariantCulture) + " dBFS, "
                      + ToneSeconds.ToString("0.0", CultureInfo.InvariantCulture) + " s");
        sb.AppendLine();

        string wav = Path.Combine(Path.GetTempPath(), "loudnessmeter-probe.wav");

        LoudnessAnalyzer? analyzer = null;
        using var capture = new LoopbackCapture((buffer, frames) => analyzer?.Process(buffer, frames));
        analyzer = new LoudnessAnalyzer(capture.SampleRate, capture.Channels);
        capture.Start();

        double original = 1.0;
        try
        {
            original = capture.VolumeScalar;
            Thread.Sleep(250);

            sb.AppendLine($"device: {capture.SampleRate} Hz / {capture.Channels} ch");
            sb.AppendLine();
            sb.AppendLine("A. frequency x volume");
            sb.AppendLine(new string('-', 84));
            sb.AppendLine($"{"freq",7}{"vol",7}{"reported dB",13}{"raw",9}{"compensated",13}{"error",9}");
            sb.AppendLine(new string('-', 84));

            var perFreq = new System.Collections.Generic.Dictionary<double, (double Min, double Max)>();

            foreach (double f in Frequencies)
            {
                WriteWav(wav, f, ToneDb, ToneSeconds);

                foreach (double v in Volumes)
                {
                    capture.SetVolumeScalar(v);
                    Thread.Sleep(320);

                    double db = capture.VolumeDb;
                    double raw = Measure(capture, analyzer, wav, 1.0);
                    double comp = Measure(capture, analyzer, wav, Math.Pow(10.0, -db / 20.0));

                    if (!perFreq.TryGetValue(f, out var range)) range = (double.MaxValue, double.MinValue);
                    perFreq[f] = (Math.Min(range.Min, comp), Math.Max(range.Max, comp));

                    sb.AppendLine(string.Format(CultureInfo.InvariantCulture,
                        "{0,6:0}{1,7:0%}{2,13:0.0}{3,9:0.00}{4,13:0.00}{5,9:0.00}",
                        f, v, db, raw, comp, comp - ToneDb));
                }
            }

            sb.AppendLine(new string('-', 84));
            sb.AppendLine("spread of the compensated reading across volumes, per frequency:");
            foreach (var kv in perFreq)
            {
                sb.AppendLine(string.Format(CultureInfo.InvariantCulture,
                    "  {0,6:0} Hz : {1,5:0.00} dB   ({2:0.00} .. {3:0.00})",
                    kv.Key, kv.Value.Max - kv.Value.Min, kv.Value.Min, kv.Value.Max));
            }

            sb.AppendLine();
            sb.AppendLine("B. reported dB vs actual attenuation (1 kHz)");
            sb.AppendLine(new string('-', 84));
            sb.AppendLine($"{"set",7}{"reported",10}{"reported dB",13}{"raw",9}{"attenuation",13}{"diff",9}");

            WriteWav(wav, 1000.0, ToneDb, ToneSeconds);

            foreach (double v in FineVolumes)
            {
                capture.SetVolumeScalar(v);
                Thread.Sleep(320);

                double db = capture.VolumeDb;
                double raw = Measure(capture, analyzer, wav, 1.0);
                double attenuation = raw - ToneDb;

                sb.AppendLine(string.Format(CultureInfo.InvariantCulture,
                    "{0,7:0.00}{1,10:0.0%}{2,13:0.0}{3,9:0.00}{4,13:0.00}{5,9:0.00}",
                    v, capture.VolumeScalar, db, raw, attenuation, attenuation - db));
            }

            sb.AppendLine(new string('-', 84));
            sb.AppendLine("diff = 实际衰减 - 上报分贝, 0 表示补偿模型精确");
        }
        catch (Exception ex)
        {
            sb.AppendLine("ERROR: " + ex.Message);
        }
        finally
        {
            capture.SetVolumeScalar(original);
            capture.Stop();
            try { File.Delete(wav); } catch { /* ignore */ }
            sb.AppendLine();
            sb.AppendLine(string.Format(CultureInfo.InvariantCulture, "volume restored to {0:0.0}%", original * 100.0));
        }

        File.WriteAllText(Path.Combine(Path.GetTempPath(), "loudnessmeter-voltest.txt"), sb.ToString());
    }

    private static double Measure(LoopbackCapture capture, LoudnessAnalyzer analyzer, string wav, double gain)
    {
        capture.SetInputGain(gain);
        Thread.Sleep(120);
        analyzer.Reset();

        PlaySound(wav, IntPtr.Zero, SND_FILENAME | SND_SYNC | SND_NODEFAULT);
        Thread.Sleep(180);

        return analyzer.GetSnapshot().SamplePeakDb;
    }

    private static void WriteWav(string path, double frequency, double amplitudeDb, double seconds)
    {
        const int fs = 48000;
        int frames = (int)(seconds * fs);
        double amp = Math.Pow(10.0, amplitudeDb / 20.0);
        int fade = fs / 50;

        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);

        int dataBytes = frames * Ch * 2;
        w.Write(Encoding.ASCII.GetBytes("RIFF"));
        w.Write(36 + dataBytes);
        w.Write(Encoding.ASCII.GetBytes("WAVEfmt "));
        w.Write(16);
        w.Write((short)1);
        w.Write((short)Ch);
        w.Write(fs);
        w.Write(fs * Ch * 2);
        w.Write((short)(Ch * 2));
        w.Write((short)16);
        w.Write(Encoding.ASCII.GetBytes("data"));
        w.Write(dataBytes);

        for (int i = 0; i < frames; i++)
        {
            double env = 1.0;
            if (i < fade) env = i / (double)fade;
            else if (i > frames - fade) env = (frames - i) / (double)fade;

            short v = (short)Math.Round(amp * env * Math.Sin(2.0 * Math.PI * frequency * i / fs) * 32767.0);
            w.Write(v);
            w.Write(v);
        }

        w.Flush();
        File.WriteAllBytes(path, ms.ToArray());
    }
}
