using System;
using System.Globalization;
using System.IO;
using System.Text;
using LoudnessMeter.Dsp;

namespace LoudnessMeter;

/// <summary>
/// Headless verification of the DSP against the EBU Tech 3341 reference signals.
/// Invoked with --selftest; writes results to a text file and exits.
/// </summary>
public static class SelfTest
{
    private const int Fs = 48000;
    private const int Ch = 2;

    public static void Run()
    {
        var sb = new StringBuilder();
        int failures = 0;

        sb.AppendLine("LoudnessMeter DSP self test");
        sb.AppendLine(new string('-', 74));
        sb.AppendLine($"{"case",-34}{"expected",10}{"measured",11}{"delta",9}  result");
        sb.AppendLine(new string('-', 74));

        failures += LoudTest(sb, "1 kHz sine -23 dBFS", Sine(1000, DbToLinear(-23)), -23.0, 0.3);
        failures += LoudTest(sb, "1 kHz sine -33 dBFS", Sine(1000, DbToLinear(-33)), -33.0, 0.3);
        failures += LoudTest(sb, "1 kHz sine -20 dBFS", Sine(1000, DbToLinear(-20)), -20.0, 0.3);
        failures += LoudTest(sb, "1 kHz sine 0 dBFS (0 LUFS ref)", Sine(1000, 1.0), 0.0, 0.3);

        failures += LoudTest(sb, "ladder -36 10s / -23 60s / -36 10s",
            Concat(Sine(1000, DbToLinear(-36), Fs, 10), Sine(1000, DbToLinear(-23), Fs, 60),
                Sine(1000, DbToLinear(-36), Fs, 10)),
            -23.0, 0.3);

        failures += LoudTest(sb, "44100 Hz, 1 kHz sine -23 dBFS", Sine(1000, DbToLinear(-23), 44100), -23.0, 0.3, 44100);

        failures += LoudTest(sb, "relative gate drops quiet half",
            Concat(Sine(1000, DbToLinear(-30), Fs, 10), Sine(1000, DbToLinear(-10), Fs, 10)),
            -10.0, 0.3);

        failures += PeakTest(sb, "true peak, 12 kHz / 45 deg phase", SinePhase(12000, 0.5, Math.PI / 4), -6.02, 0.45);

        sb.AppendLine(new string('-', 74));
        sb.AppendLine(failures == 0 ? "ALL PASS" : $"{failures} FAILED");

        string path = Path.Combine(Path.GetTempPath(), "loudnessmeter-selftest.txt");
        File.WriteAllText(path, sb.ToString());
    }

    private static int LoudTest(StringBuilder sb, string name, float[] data, double expected, double tolerance,
        int sampleRate = Fs)
    {
        var analyzer = new LoudnessAnalyzer(sampleRate, Ch);
        analyzer.Process(data, data.Length / Ch);
        LoudnessAnalyzer.Snapshot s = analyzer.GetSnapshot();

        double measured = s.Integrated;
        bool pass = !double.IsInfinity(measured) && Math.Abs(measured - expected) <= tolerance;
        Append(sb, name, expected, measured, pass);
        return pass ? 0 : 1;
    }

    private static int PeakTest(StringBuilder sb, string name, float[] data, double expected, double tolerance)
    {
        var analyzer = new LoudnessAnalyzer(Fs, Ch);
        analyzer.Process(data, data.Length / Ch);
        LoudnessAnalyzer.Snapshot s = analyzer.GetSnapshot();

        double measured = s.TruePeakDb;
        bool pass = !double.IsInfinity(measured) && Math.Abs(measured - expected) <= tolerance;
        Append(sb, name, expected, measured, pass);
        sb.AppendLine(new string(' ', 4) + $"sample peak {s.SamplePeakDb:0.00} dBFS (oversampling gain {measured - s.SamplePeakDb:0.00} dB)");
        return pass ? 0 : 1;
    }

    private static void Append(StringBuilder sb, string name, double expected, double measured, bool pass)
    {
        double delta = double.IsInfinity(measured) ? double.NaN : measured - expected;
        sb.AppendLine(string.Format(CultureInfo.InvariantCulture,
            "{0,-34}{1,10:0.00}{2,11:0.00}{3,9:0.00}  {4}",
            name, expected, measured, delta, pass ? "PASS" : "FAIL"));
    }

    private static double DbToLinear(double db) => Math.Pow(10.0, db / 20.0);

    private static float[] Sine(double frequency, double amplitude, int sampleRate = Fs, double seconds = 10.0)
        => SinePhase(frequency, amplitude, 0.0, sampleRate, seconds);

    private static float[] SinePhase(double frequency, double amplitude, double phase,
        int sampleRate = Fs, double seconds = 10.0)
    {
        int frames = (int)Math.Round(seconds * sampleRate);
        var buffer = new float[frames * Ch];
        for (int i = 0; i < frames; i++)
        {
            float v = (float)(amplitude * Math.Sin(2.0 * Math.PI * frequency * i / sampleRate + phase));
            buffer[i * Ch] = v;
            buffer[i * Ch + 1] = v;
        }

        return buffer;
    }

    private static float[] Concat(params float[][] parts)
    {
        int total = 0;
        foreach (float[] p in parts) total += p.Length;
        var result = new float[total];
        int offset = 0;
        foreach (float[] p in parts)
        {
            Array.Copy(p, 0, result, offset, p.Length);
            offset += p.Length;
        }

        return result;
    }
}
