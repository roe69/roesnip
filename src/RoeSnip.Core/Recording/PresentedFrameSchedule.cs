using System;

namespace RoeSnip.Core.Recording;

/// <summary>Source cadence numbers for the pacing log line, carried on each queued frame.
/// <see cref="LockN"/> 0 = no steady cadence (time-grid fallback).</summary>
public readonly record struct SourcePacing(int FramesSeen, double IntervalMs, int LockN, int Gaps);

/// <summary>Picks recording frames and stamps them on the SOURCE's presentation clock (compositor
/// pts: mutter Header meta, WGC SystemRelativeTime, scksnap arrival), never the poll or callback time.
///
/// Cadence lock: the source's frame interval is the mean of the last 24 presentation deltas
/// (<see cref="Observe"/>, every source frame the caller sees) that sit within 40% of their median.
/// When at least 12 deltas exist, 3/4 of them are that close and the source is not slower than
/// 0.9x the target, it is steady and every Nth presented frame is taken, N = the smallest integer
/// with sourceHz / N &lt;= target * 1.015 (180 Hz at 50 -> 4 = 45 fps, 144 at 50 -> 3, 60 at 50 -> 2,
/// 60 at 60 -> 1), with a 0.05 hysteresis so a source at a boundary does not flip N. Uniform content
/// steps win over frame count; the smallest such N always keeps the rate above half the target
/// (sourceHz / (N - 1) &gt; target), so no higher uniform option is ever passed over. N is counted
/// by presentation time (round(delta / interval)), so a dropped or unseen source frame does not
/// shift the phase.
///
/// No steady cadence (damage-driven content: typing, a paused video): a time grid on the same
/// clock - a due time advanced by the interval per taken frame, a frame up to 1/8 interval early
/// counts as due, and the next due is at least half an interval after the frame taken (no burst
/// pairs after a late frame). In both modes a frame a poller offers again after it stayed the
/// newest for a whole output interval is taken (motion stopped: the final state is not lost; a
/// callback source such as WGC never offers a frame twice).
///
/// Stamps are pts + offset, the offset fixed when the take starts or resumes (<see cref="Restart"/>)
/// so the first frame lands on "now" and every later interval is the exact pts gap. Unknown pts (0)
/// stamps now; a pts that would land over an interval in the future or before the last stamp
/// stamps now and re-bases the offset. Stamps strictly increase. Allocation-free after
/// construction.</summary>
public struct PresentedFrameSchedule
{
    private const int Window = 24;
    private const int MinSamples = 12;
    /// <summary>sourceHz / N may exceed the target by this much (59.9 vs 60 Hz monitors).</summary>
    private const double RateTolerance = 1.015;

    private readonly long _interval;
    private readonly long _freq;
    private readonly long[] _deltas;
    private readonly long[] _sorted;
    private int _count;
    private int _next;
    private long _lastObserved;   // pts of the newest source frame seen, 0 = none
    private long _observedAt;     // now when it was seen
    private long _sourceInterval; // median per-frame delta, 0 = unknown
    private int _lockN;           // 0 = unlocked
    private long _anchor;         // pts of the last source frame taken, 0 = none
    private long _nextDue;        // stamp domain
    private long _offset;
    private long _lastStamp;
    private bool _started;
    private int _seen;
    private int _gaps;

    /// <param name="tickFrequency">Ticks per second of the clock both the presented and the now
    /// ticks are on (Stopwatch.Frequency in production).</param>
    public PresentedFrameSchedule(int targetFps, long tickFrequency)
    {
        if (targetFps <= 0) throw new ArgumentOutOfRangeException(nameof(targetFps), targetFps, "targetFps must be positive.");
        if (tickFrequency <= 0) throw new ArgumentOutOfRangeException(nameof(tickFrequency), tickFrequency, "tickFrequency must be positive.");
        _interval = tickFrequency / targetFps;
        _freq = tickFrequency;
        _deltas = new long[Window];
        _sorted = new long[Window];
        _count = 0;
        _next = 0;
        _lastObserved = 0;
        _observedAt = 0;
        _sourceInterval = 0;
        _lockN = 0;
        _anchor = 0;
        _nextDue = 0;
        _offset = 0;
        _lastStamp = long.MinValue;
        _started = false;
        _seen = 0;
        _gaps = 0;
    }

    public readonly long IntervalTicks => _interval;

    /// <summary>Estimated source frame interval in ticks, 0 while unknown.</summary>
    public readonly long SourceIntervalTicks => _sourceInterval;

    /// <summary>Every Nth source frame is taken; 0 = no steady cadence (time grid).</summary>
    public readonly int LockN => _lockN;

    public readonly SourcePacing Pacing => new(_seen, _sourceInterval * 1000.0 / _freq, _lockN, _gaps);

    /// <summary>Ticks between taken frames: N source intervals when locked, else the target interval.</summary>
    public readonly long OutputIntervalTicks => _lockN > 0 ? _lockN * _sourceInterval : _interval;

    /// <summary>Presentation time from which the next frame can be due (pollers use it to skip
    /// round trips); 0 before the first frame.</summary>
    public readonly long NextDuePresented => !_started ? 0
        : _lockN > 0 && _anchor > 0 ? _anchor + _lockN * _sourceInterval - _sourceInterval / 2
        : _nextDue - _offset - _interval / 8;

    /// <summary>A new source frame presented at <paramref name="presentedTicks"/> was seen;
    /// <paramref name="frames"/> source frames were presented since the previous one seen (a poller
    /// that missed some passes its sequence delta). Repeats of the same pts are ignored.</summary>
    public void Observe(long presentedTicks, long nowTicks, int frames = 1)
    {
        if (presentedTicks <= 0 || _deltas is null) return;
        if (_lastObserved > 0)
        {
            if (presentedTicks <= _lastObserved) return;
            frames = Math.Max(1, frames);
            long span = presentedTicks - _lastObserved;
            // A steady source that presented nothing for over 1.5 intervals.
            if (_lockN > 0 && span * 2 > (2L * frames + 1) * _sourceInterval) _gaps++;
            _deltas[_next] = span / frames;
            _next = (_next + 1) % Window;
            if (_count < Window) _count++;
            Estimate();
            _seen += frames;
        }
        else
        {
            _seen++;
        }
        _lastObserved = presentedTicks;
        _observedAt = nowTicks;
    }

    private void Estimate()
    {
        if (_count < 3)
        {
            _sourceInterval = 0;
            _lockN = 0;
            return;
        }
        // Insertion sort: at most Window elements.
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
        long median = _sorted[_count / 2];
        if (median <= 0)
        {
            _sourceInterval = 0;
            _lockN = 0;
            return;
        }
        // The median rejects outliers; the mean of the deltas near it is the interval (a lone
        // delta carries both frames' pts jitter, the mean of consecutive ones mostly cancels it).
        int steady = 0;
        long sum = 0;
        for (int i = 0; i < _count; i++)
        {
            if (Math.Abs(_deltas[i] - median) * 10 <= median * 4)
            {
                steady++;
                sum += _deltas[i];
            }
        }
        _sourceInterval = sum / steady;
        // x = how many source frames fit in one target interval. A source slower than the target
        // (x under 0.9: damage-driven content that happened to look regular) is never locked:
        // decimating it gains nothing and would hold quick changes back.
        double x = _interval / (_sourceInterval * RateTolerance);
        if (_count < MinSamples || steady * 4 < _count * 3 || x < 0.9)
        {
            _lockN = 0;
            return;
        }
        int n = Math.Max(1, (int)Math.Ceiling(x - 1e-9));
        // Hysteresis: a source right at a boundary (120 Hz at 60 fps) must not flip N on jitter.
        if (_lockN > 0 && n != _lockN && x > _lockN - 1 - 0.05 && x <= _lockN + 0.05) return;
        _lockN = n;
    }

    /// <summary>True when a frame presented at <paramref name="presentedTicks"/> (0 = unknown, e.g. a
    /// cursor-only change or a region move) should be taken. Call <see cref="Observe"/> for it
    /// first and <see cref="Accept"/> once it was read.</summary>
    public readonly bool IsDue(long presentedTicks, long nowTicks)
    {
        if (!_started) return true;
        if (presentedTicks > 0 && presentedTicks == _lastObserved && nowTicks - _observedAt >= OutputIntervalTicks)
        {
            return true; // nothing newer for a whole output interval: motion stopped, keep the last state
        }
        if (_lockN > 0 && _anchor > 0 && presentedTicks > _anchor)
        {
            long k = (presentedTicks - _anchor + _sourceInterval / 2) / _sourceInterval;
            return k >= _lockN;
        }
        return Stamp(presentedTicks, nowTicks, out _) >= _nextDue - _interval / 8;
    }

    /// <summary>Takes a frame and returns its stamp. <paramref name="presentedTicks"/> is the read
    /// content's own presentation time; <paramref name="sourceFrame"/> false keeps the cadence
    /// anchor (the content time is not a source frame's pts).</summary>
    public long Accept(long presentedTicks, long nowTicks, bool sourceFrame = true)
    {
        long stamp;
        bool valid;
        if (!_started)
        {
            valid = presentedTicks > 0;
            if (valid) _offset = nowTicks - presentedTicks;
            stamp = nowTicks;
            _anchor = 0;
        }
        else
        {
            stamp = Stamp(presentedTicks, nowTicks, out valid);
            if (!valid && presentedTicks > 0)
            {
                _offset = nowTicks - presentedTicks; // another clock or a jump: re-base
                valid = true;
            }
        }
        if (_lastStamp != long.MinValue) stamp = Math.Max(stamp, _lastStamp + 1);
        if (valid && sourceFrame && presentedTicks > 0) _anchor = presentedTicks;
        _nextDue = _lockN > 0 && _sourceInterval > 0
            ? stamp + _lockN * _sourceInterval - _sourceInterval / 2
            : _started ? Math.Max(_nextDue + _interval, stamp + _interval / 2) : stamp + _interval;
        _lastStamp = stamp;
        _started = true;
        return stamp;
    }

    /// <summary>The next accepted frame is stamped "now" (call while paused: content presented
    /// during the pause must not land before the pause on the media clock).</summary>
    public void Restart() => _started = false;

    private readonly long Stamp(long presentedTicks, long nowTicks, out bool valid)
    {
        if (presentedTicks > 0)
        {
            long s = presentedTicks + _offset;
            if (s <= nowTicks + _interval && (_lastStamp == long.MinValue || s >= _lastStamp - _interval))
            {
                valid = true;
                return s;
            }
        }
        valid = false;
        return nowTicks;
    }
}
