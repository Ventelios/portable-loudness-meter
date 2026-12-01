using System;
using System.Collections.Generic;

namespace LoudnessMeter.Dsp;

/// <summary>
/// ITU-R BS.1770-4 loudness measurement:
/// K-weighting, 400 ms momentary blocks with 100 ms hop, 3 s short-term window,
/// gated integrated loudness (absolute -70 LUFS + relative -10 LU), and true peak.
/// </summary>
public sealed class LoudnessAnalyzer
{
    private const double AbsoluteGateLufs = -70.0;
    private const double RelativeGateLu = -10.0;
    private const int MomentarySegments = 4;
    private const int ShortTermSegments = 30;
    private const double Offset = -0.691;

    private readonly object _sync = new();
    private readonly int _channels;
    private readonly int _sampleRate;
    private readonly double[] _gains;
    private readonly KWeightingFilter _filter;
    private readonly TruePeakMeter _truePeak;
    private readonly int _segmentLength;

    private readonly double[] _channelSumSq;
    private int _segmentPos;

    private readonly List<Segment> _segments = new(ShortTermSegments + 4);
    private readonly List<double> _blockZ = new(4096);
    private int _skipBlocks;

    private double _momentary = double.NegativeInfinity;
    private double _shortTerm = double.NegativeInfinity;
    private double _integrated = double.NegativeInfinity;
    private long _totalFrames;

    private readonly record struct Segment(double WeightedSumSq, int SampleCount);

    public LoudnessAnalyzer(int sampleRate, int channels)
    {
        _sampleRate = sampleRate;
        _channels = Math.Clamp(channels, 1, 8);
        _gains = new double[_channels];
        for (int c = 0; c < _channels; c++) _gains[c] = 1.0;

        // 5.1 layout L R C LFE Ls Rs: LFE is excluded, surrounds get +1.5 dB.
        if (_channels == 6)
        {
            _gains[3] = 0.0;
            _gains[4] = 1.41;
            _gains[5] = 1.41;
        }

        _segmentLength = Math.Max(1, (int)Math.Round(sampleRate * 0.1));
        _channelSumSq = new double[_channels];
        _filter = new KWeightingFilter(sampleRate, _channels);
        _truePeak = new TruePeakMeter(_channels);
    }

    public int SampleRate => _sampleRate;
    public int Channels => _channels;

    public Snapshot GetSnapshot()
    {
        lock (_sync)
        {
            return new Snapshot(
                _momentary,
                _shortTerm,
                _integrated,
                TruePeakMeter.ToDb(_truePeak.TruePeakLinear),
                TruePeakMeter.ToDb(_truePeak.SamplePeakLinear),
                (double)_totalFrames / _sampleRate);
        }
    }

    public void Process(float[] interleaved, int frames)
    {
        if (frames <= 0) return;

        lock (_sync)
        {
            int ch = _channels;
            int limit = Math.Min(frames, interleaved.Length / ch);

            for (int f = 0; f < limit; f++)
            {
                int o = f * ch;
                for (int c = 0; c < ch; c++)
                {
                    double x = interleaved[o + c];
                    _truePeak.Push(c, x);
                    double y = _filter.Process(c, x);
                    _channelSumSq[c] += y * y;
                }

                if (++_segmentPos >= _segmentLength) CloseSegment();
            }

            _totalFrames += limit;
        }
    }

    public void Reset()
    {
        lock (_sync)
        {
            _segments.Clear();
            _blockZ.Clear();
            _filter.Reset();
            _truePeak.Reset();
            Array.Clear(_channelSumSq);
            _segmentPos = 0;
            _totalFrames = 0;
            _skipBlocks = 0;
            _momentary = double.NegativeInfinity;
            _shortTerm = double.NegativeInfinity;
            _integrated = double.NegativeInfinity;
        }
    }

    private void CloseSegment()
    {
        double sum = 0.0;
        for (int c = 0; c < _channels; c++)
        {
            sum += _gains[c] * _channelSumSq[c];
            _channelSumSq[c] = 0.0;
        }

        _segmentPos = 0;
        _segments.Add(new Segment(sum, _segmentLength));
        if (_segments.Count > ShortTermSegments) _segments.RemoveAt(0);

        int n = _segments.Count;

        _momentary = n >= MomentarySegments ? WindowLoudness(n, MomentarySegments) : double.NegativeInfinity;
        _shortTerm = n >= ShortTermSegments ? WindowLoudness(n, ShortTermSegments) : double.NegativeInfinity;

        if (n >= MomentarySegments)
        {
            double z = WindowMeanSquare(n, MomentarySegments);

            // Blocks that straddle a compensation-gain jump are scaled inconsistently.
            // Keep them out of the integrated value so moving the slider cannot poison it.
            if (_skipBlocks > 0)
            {
                _skipBlocks--;
            }
            else
            {
                _blockZ.Add(z);
                _integrated = ComputeIntegrated();
            }
        }
    }

    /// <summary>
    /// Tells the analyser that the input gain just changed, so the next few 400 ms windows
    /// are excluded from the integrated loudness.
    /// </summary>
    public void MarkDiscontinuity(int blocks = 6)
    {
        lock (_sync) _skipBlocks = Math.Max(_skipBlocks, blocks);
    }

    private double WindowMeanSquare(int n, int count)
    {
        int start = Math.Max(0, n - count);
        double sum = 0.0;
        int samples = 0;
        for (int i = start; i < n; i++)
        {
            sum += _segments[i].WeightedSumSq;
            samples += _segments[i].SampleCount;
        }

        return samples == 0 ? 0.0 : sum / samples;
    }

    private double WindowLoudness(int n, int count)
    {
        double z = WindowMeanSquare(n, count);
        return z <= 0.0 ? double.NegativeInfinity : Offset + 10.0 * Math.Log10(z);
    }

    private double ComputeIntegrated()
    {
        if (_blockZ.Count == 0) return double.NegativeInfinity;

        double sum = 0.0;
        int count = 0;
        foreach (double z in _blockZ)
        {
            if (z <= 0.0) continue;
            if (Offset + 10.0 * Math.Log10(z) <= AbsoluteGateLufs) continue;
            sum += z;
            count++;
        }

        if (count == 0 || sum <= 0.0) return double.NegativeInfinity;

        double relativeGate = Offset + 10.0 * Math.Log10(sum / count) + RelativeGateLu;

        double sum2 = 0.0;
        int count2 = 0;
        foreach (double z in _blockZ)
        {
            if (z <= 0.0) continue;
            double l = Offset + 10.0 * Math.Log10(z);
            if (l <= AbsoluteGateLufs || l <= relativeGate) continue;
            sum2 += z;
            count2++;
        }

        if (count2 == 0 || sum2 <= 0.0) return double.NegativeInfinity;
        return Offset + 10.0 * Math.Log10(sum2 / count2);
    }

    public readonly record struct Snapshot(
        double Momentary,
        double ShortTerm,
        double Integrated,
        double TruePeakDb,
        double SamplePeakDb,
        double Seconds);
}
