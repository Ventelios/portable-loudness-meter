using System;

namespace LoudnessMeter.Dsp;

/// <summary>
/// True-peak meter: 4x oversampling with a polyphase windowed-sinc interpolator.
/// Detects inter-sample peaks that a plain sample-peak meter misses.
/// </summary>
public sealed class TruePeakMeter
{
    private const int Taps = 16;
    private const int Phases = 4;
    private const int Center = Taps / 2 - 1;

    private static readonly double[][] Coeffs = BuildCoefficients();

    private readonly int _channels;
    private readonly double[][] _history;
    private readonly int[] _cursor;
    private double _samplePeak;
    private double _truePeak;

    public TruePeakMeter(int channels)
    {
        _channels = channels;
        _history = new double[channels][];
        _cursor = new int[channels];
        for (int c = 0; c < channels; c++)
        {
            _history[c] = new double[Taps];
            _cursor[c] = 0;
        }
    }

    public double TruePeakLinear => _truePeak;
    public double SamplePeakLinear => _samplePeak;

    public void Push(int channel, double sample)
    {
        double abs = Math.Abs(sample);
        if (abs > _samplePeak) _samplePeak = abs;

        double[] hist = _history[channel];
        int cur = _cursor[channel];

        hist[cur] = sample;
        cur = cur + 1 == Taps ? 0 : cur + 1;
        _cursor[channel] = cur;

        // Reconstruct inter-sample values around x[n-Center]; phase 0 is the sample itself.
        for (int p = 1; p < Phases; p++)
        {
            double[] h = Coeffs[p];
            double acc = 0.0;
            int idx = cur;
            for (int j = 0; j < Taps; j++)
            {
                idx = idx == 0 ? Taps - 1 : idx - 1;
                acc += hist[idx] * h[j];
            }

            double aa = Math.Abs(acc);
            if (aa > _truePeak) _truePeak = aa;
        }

        if (abs > _truePeak) _truePeak = abs;
    }

    public void Reset()
    {
        _samplePeak = 0;
        _truePeak = 0;
        for (int c = 0; c < _channels; c++)
        {
            Array.Clear(_history[c]);
            _cursor[c] = 0;
        }
    }

    public static double ToDb(double linear) => linear <= 0 ? double.NegativeInfinity : 20.0 * Math.Log10(linear);

    private static double[][] BuildCoefficients()
    {
        var result = new double[Phases][];
        for (int p = 0; p < Phases; p++)
        {
            var h = new double[Taps];
            double sum = 0.0;
            for (int j = 0; j < Taps; j++)
            {
                // x[n-j] sits at time (n-j); the target instant is n-Center+p/Phases.
                double u = j - Center + p / (double)Phases;
                double sinc = Math.Abs(u) < 1e-9 ? 1.0 : Math.Sin(Math.PI * u) / (Math.PI * u);
                double window = 0.5 - 0.5 * Math.Cos(2.0 * Math.PI * (j + 0.5) / Taps);
                h[j] = sinc * window;
                sum += h[j];
            }

            if (Math.Abs(sum) > 1e-9)
            {
                for (int j = 0; j < Taps; j++) h[j] /= sum;
            }

            result[p] = h;
        }

        return result;
    }
}
