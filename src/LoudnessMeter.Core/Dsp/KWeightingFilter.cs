using System;

namespace LoudnessMeter.Dsp;

/// <summary>
/// ITU-R BS.1770-4 / EBU R128 K-weighting filter (two cascaded biquads, per channel).
/// Coefficients are derived from the analog prototypes so any sample rate is supported.
/// </summary>
public sealed class KWeightingFilter
{
    private readonly double _b0, _b1, _b2, _a1, _a2;
    private readonly double _c0, _c1, _c2, _d1, _d2;
    private readonly double[] _s1, _s2, _s3, _s4;

    public KWeightingFilter(int sampleRate, int channels)
    {
        if (sampleRate <= 0) throw new ArgumentOutOfRangeException(nameof(sampleRate));

        _s1 = new double[channels];
        _s2 = new double[channels];
        _s3 = new double[channels];
        _s4 = new double[channels];

        double fs = sampleRate;

        // Stage 1: high shelf (the "+4 dB above 1.7 kHz" part of the K curve)
        double f0 = 1681.974450955533;
        double gainDb = 3.999843853973347;
        double q = 0.7071752369554196;

        double k = Math.Tan(Math.PI * f0 / fs);
        double vh = Math.Pow(10.0, gainDb / 20.0);
        double vb = Math.Pow(vh, 0.4996667741545416);
        double a0 = 1.0 + k / q + k * k;

        _b0 = (vh + vb * k / q + k * k) / a0;
        _b1 = 2.0 * (k * k - vh) / a0;
        _b2 = (vh - vb * k / q + k * k) / a0;
        _a1 = 2.0 * (k * k - 1.0) / a0;
        _a2 = (1.0 - k / q + k * k) / a0;

        // Stage 2: RLB high pass (the "cut everything below ~40 Hz" part)
        f0 = 38.13547087602444;
        q = 0.5003270373238773;

        k = Math.Tan(Math.PI * f0 / fs);
        a0 = 1.0 + k / q + k * k;

        _c0 = 1.0 / a0;
        _c1 = -2.0 / a0;
        _c2 = 1.0 / a0;
        _d1 = 2.0 * (k * k - 1.0) / a0;
        _d2 = (1.0 - k / q + k * k) / a0;
    }

    /// <summary>Processes one sample of the given channel and returns the K-weighted value.</summary>
    public double Process(int channel, double x)
    {
        // Stage 1 - direct form II transposed
        double y1 = _b0 * x + _s1[channel];
        _s1[channel] = _b1 * x - _a1 * y1 + _s2[channel];
        _s2[channel] = _b2 * x - _a2 * y1;

        // Stage 2
        double y2 = _c0 * y1 + _s3[channel];
        _s3[channel] = _c1 * y1 - _d1 * y2 + _s4[channel];
        _s4[channel] = _c2 * y1 - _d2 * y2;

        return y2;
    }

    public void Reset()
    {
        Array.Clear(_s1);
        Array.Clear(_s2);
        Array.Clear(_s3);
        Array.Clear(_s4);
    }
}
