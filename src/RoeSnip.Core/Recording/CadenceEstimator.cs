using System;

namespace RoeSnip.Core.Recording;

/// <summary>Whether a source frame changed the recorded region: from the compositor's damage
/// (mutter VideoDamage meta, SCK dirty rects) or unknown (no signal: the frame may have changed it).</summary>
public enum RegionChange : byte
{
    Unknown = 0,
    Changed = 1,
    Unchanged = 2,
}

/// <summary>What the cadence lock counts: stream frames, region content changes, or nothing (time grid).</summary>
public enum LockBasis : byte
{
    None = 0,
    Stream = 1,
    Content = 2,
}

/// <summary>Fundamental interval of the last 24 deltas of a series that may skip beats (frames the
/// reader never saw). A delta is steady when it is within the tolerance (1/5 of the interval, at
/// least the jitter floor, at most 3/10) of a whole multiple 1..maxMultiple of it. Candidates are
/// the 1/8, 1/4 and 1/2 order statistics; the one with the most steady deltas wins (ties: the
/// smaller), then it is refitted twice as sum of deltas / sum of multiples over the deltas within
/// 2/5 of a multiple (wider than the tolerance, so timing jitter does not bias it). Steady = at
/// least 12 deltas, 3/4 of them steady, 1/4 single beats (an irregular vsync-quantised series fits
/// multiples of one vsync but rarely repeats one beat) and 2/3 within half the tolerance or the
/// jitter floor (3, 4 and 5 vsyncs mixed fit their mean with the 4s tight: about half). Content changes
/// (maxMultiple 1) use <see cref="EstimateSingleBeats"/>. Allocation-free after construction.</summary>
public sealed class CadenceEstimator
{
    public const int Window = 24;
    public const int MinSamples = 12;

    private readonly int _maxMultiple;
    private readonly long[] _deltas = new long[Window];
    private readonly long[] _sorted = new long[Window];
    private int _count;
    private int _next;

    /// <param name="maxMultiple">Largest number of beats one delta may span (1 = every beat is seen).</param>
    public CadenceEstimator(int maxMultiple = 8) => _maxMultiple = Math.Max(1, maxMultiple);

    /// <summary>Fitted fundamental in ticks; 0 while unknown (set even when not <see cref="Steady"/>).</summary>
    public long Interval { get; private set; }

    public bool Steady { get; private set; }

    public int Count => _count;

    /// <param name="jitterFloor">Smallest tolerance in ticks (timing noise, or the stream interval
    /// when the deltas are quantised to stream frames).</param>
    public void Add(long delta, long jitterFloor = 0)
    {
        if (delta <= 0) return;
        _deltas[_next] = delta;
        _next = (_next + 1) % Window;
        if (_count < Window) _count++;
        Estimate(jitterFloor);
    }

    private void Estimate(long floor)
    {
        if (_count < 3)
        {
            Interval = 0;
            Steady = false;
            return;
        }
        for (int i = 0; i < _count; i++)
        {
            long v = _deltas[i];
            int j = i - 1;
            while (j >= 0 && _sorted[j] > v)
            {
                _sorted[j + 1] = _sorted[j];
                j--;
            }
            _sorted[j + 1] = v;
        }
        if (_maxMultiple == 1)
        {
            EstimateSingleBeats(floor);
            return;
        }
        long best = 0;
        int bestSteady = -1;
        for (int c = 0; c < 3; c++)
        {
            long candidate = _sorted[c == 0 ? _count / 8 : c == 1 ? _count / 4 : _count / 2];
            Fit(candidate, floor, out int steady, out _, out _, out long fitted);
            if (steady > bestSteady || (steady == bestSteady && fitted > 0 && fitted < best))
            {
                bestSteady = steady;
                best = fitted;
            }
        }
        int ones = 0, tight = 0;
        for (int pass = 0; pass < 2 && best > 0; pass++)
        {
            Fit(best, floor, out bestSteady, out ones, out tight, out long refit);
            if (refit <= 0) break;
            best = refit;
        }
        Interval = Math.Max(0, best);
        Steady = best > 0 && _count >= MinSamples && bestSteady * 4 >= _count * 3 && ones * 4 >= _count
            && tight * 3 >= _count * 2;
    }

    /// <summary>Every beat seen (content changes): the interval is the plain mean of the deltas
    /// within half to twice the median (stream-quantised times spread both ways evenly, so a fit
    /// that drops the tails drifts); steady when 3/4 are within the tolerance of it.</summary>
    private void EstimateSingleBeats(long floor)
    {
        long median = _sorted[_count / 2];
        long sum = 0;
        int n = 0;
        for (int i = 0; i < _count; i++)
        {
            long d = _deltas[i];
            if (d * 2 < median || d > median * 2) continue;
            sum += d;
            n++;
        }
        long c = n > 0 ? sum / n : 0;
        Interval = c;
        if (c <= 0)
        {
            Steady = false;
            return;
        }
        long tol = Math.Min(Math.Max(c / 5, floor), c * 45 / 100);
        int steady = 0;
        for (int i = 0; i < _count; i++)
        {
            if (Math.Abs(_deltas[i] - c) <= tol) steady++;
        }
        Steady = _count >= MinSamples && steady * 4 >= _count * 3;
    }

    private void Fit(long c, long floor, out int steady, out int ones, out int tight, out long fitted)
    {
        steady = 0;
        ones = 0;
        tight = 0;
        fitted = 0;
        if (c <= 0) return;
        long tol = Math.Min(Math.Max(c / 5, floor), c * 3 / 10);
        long band = c * 2 / 5;
        long sumD = 0, sumK = 0;
        for (int i = 0; i < _count; i++)
        {
            long d = _deltas[i];
            long k = (d + c / 2) / c;
            if (k < 1 || k > _maxMultiple) continue;
            long err = Math.Abs(d - k * c);
            if (err <= band)
            {
                sumD += d;
                sumK += k;
            }
            if (err > tol) continue;
            if (err * 2 <= tol || err <= floor) tight++;
            steady++;
            if (k == 1) ones++;
        }
        if (sumK > 0) fitted = sumD / sumK;
    }
}
