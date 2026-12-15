using System;

namespace RoeSnip.Core.Recording;

/// <summary>Source cadence numbers for the pacing log line, carried on each queued frame.
/// <see cref="LockN"/> 0 = no steady cadence (time-grid fallback); with <see cref="Basis"/> Content
/// it counts region content changes, else stream frames. <see cref="ContentKnown"/> false = the
/// source reports no region-change signal.</summary>
public readonly record struct SourcePacing(int FramesSeen, double IntervalMs, int LockN, int Gaps,
    int ContentChanges = 0, double ContentIntervalMs = 0, LockBasis Basis = LockBasis.None, bool ContentKnown = false);

/// <summary>Picks recording frames and stamps them on the SOURCE's presentation clock (compositor
/// pts: mutter Header meta, WGC SystemRelativeTime, scksnap arrival), never the poll or callback time.
///
/// Stream lock: the stream's fundamental frame interval comes from <see cref="CadenceEstimator"/>
/// over the deltas between frames seen (<see cref="Observe"/>), so frames the reader never saw (a
/// delta of 2 or 3 frames) do not break it. When steady and not slower than 0.9x the target, every
/// Nth presented frame is taken, N = the smallest integer with sourceHz / N &lt;= target * 1.015
/// (180 Hz at 50 -> 4, 144 -> 3, 60 -> 2; 60 at 60 -> 1), with a 0.05 hysteresis. N is counted by
/// presentation time (round(delta / interval)); a missed Nth frame takes the next one seen and the
/// count restarts from it.
///
/// Content lock: when the source says which frames changed the recorded region (<see cref="RegionChange"/>),
/// the change times get their own estimate (every change is seen, so no multiples; 1.5 stream
/// intervals of tolerance, as they sit on stream frames and slip by one). Content steady, at least
/// 1.5x slower than the stream and leaving 1/4 of recent frames unchanged (60 Hz video on a 180 Hz
/// desktop something else repaints) locks to every Mth content change instead (M by the same rule
/// with a 6% rate tolerance: 60 Hz at 50 -> 2 = 30 fps, at 60 -> 1), so each emitted frame covers
/// the same number of content steps. Changes are counted, not timed. A frame whose region did not
/// change is never taken while the content signal is known (it would only take the slot of the
/// change after it).
///
/// No steady cadence (typing, bursts): a time grid on the same clock - a due time advanced by the
/// interval per taken frame, a frame up to 1/8 interval early counts as due. In every mode an
/// emitted interval is at least half the target interval. The newest frame is taken once nothing
/// newer came for a whole output interval (motion stopped: the final state is not lost), stamped no
/// earlier than that half interval after the last.
///
/// Stamps are pts + offset, the offset fixed when the take starts or resumes (<see cref="Restart"/>)
/// so the first frame lands on "now" and every later interval is the exact pts gap (content lock:
/// the pts of the change the frame shows). Unknown pts (0) stamps now; a pts that would land over an
/// interval in the future or before the last stamp stamps now and re-bases the offset. Stamps
/// strictly increase. Allocation-free after construction.</summary>
public struct PresentedFrameSchedule
{
    /// <summary>sourceHz / N may exceed the target by this much (59.9 vs 60 Hz monitors).</summary>
    private const double RateTolerance = 1.015;
    /// <summary>Content: its interval is a mean of stream-quantised change times, a few % noisy.</summary>
    private const double ContentRateTolerance = 1.06;

    private readonly long _interval;
    private readonly long _freq;
    private readonly long _jitter;  // 1.5 ms: timing noise every cadence fit tolerates
    private readonly CadenceEstimator _stream;
    private readonly CadenceEstimator _content;
    private long _lastObserved;   // pts of the newest source frame seen, 0 = none
    private long _observedAt;     // now when it was seen
    private int _lockN;           // 0 = unlocked
    private LockBasis _basis;
    private long _anchor;         // pts of the last source frame taken, 0 = none
    private long _nextDue;        // stamp domain
    private long _offset;
    private long _lastStamp;
    private bool _started;
    private int _seen;
    private int _gaps;
    private bool _contentKnown;
    private int _changes;
    private long _lastChange;     // pts of the newest region change, 0 = none
    private long _lastChangeAt;   // now when it was seen
    private bool _pending;        // a change seen since the last frame taken
    private long _contentAnchor;  // pts of the change the last taken frame showed, 0 = none
    private int _anchorChanges;   // _changes when the last frame was taken
    private uint _unchangedBits;  // last 32 frames with a signal, 1 = region unchanged

    /// <param name="tickFrequency">Ticks per second of the clock both the presented and the now
    /// ticks are on (Stopwatch.Frequency in production).</param>
    public PresentedFrameSchedule(int targetFps, long tickFrequency)
    {
        if (targetFps <= 0) throw new ArgumentOutOfRangeException(nameof(targetFps), targetFps, "targetFps must be positive.");
        if (tickFrequency <= 0) throw new ArgumentOutOfRangeException(nameof(tickFrequency), tickFrequency, "tickFrequency must be positive.");
        _interval = tickFrequency / targetFps;
        _freq = tickFrequency;
        _stream = new CadenceEstimator();
        _content = new CadenceEstimator(1); // every change is seen: no multiples
        _jitter = tickFrequency * 3 / 2000;
        _lastObserved = 0;
        _observedAt = 0;
        _lockN = 0;
        _basis = LockBasis.None;
        _anchor = 0;
        _nextDue = 0;
        _offset = 0;
        _lastStamp = long.MinValue;
        _started = false;
        _seen = 0;
        _gaps = 0;
        _contentKnown = false;
        _changes = 0;
        _lastChange = 0;
        _lastChangeAt = 0;
        _pending = false;
        _contentAnchor = 0;
        _anchorChanges = 0;
        _unchangedBits = 0;
    }

    public readonly long IntervalTicks => _interval;

    /// <summary>Fitted stream frame interval in ticks, 0 while unknown.</summary>
    public readonly long SourceIntervalTicks => _stream?.Interval ?? 0;

    /// <summary>Fitted interval between region content changes in ticks, 0 while unknown.</summary>
    public readonly long ContentIntervalTicks => _content?.Interval ?? 0;

    /// <summary>Every Nth frame (stream) or change (content) is taken; 0 = time grid.</summary>
    public readonly int LockN => _lockN;

    public readonly LockBasis Basis => _basis;

    public readonly SourcePacing Pacing => new(_seen, SourceIntervalTicks * 1000.0 / _freq, _lockN, _gaps,
        _changes, ContentIntervalTicks * 1000.0 / _freq, _basis, _contentKnown);

    /// <summary>Ticks between taken frames: N basis intervals when locked, else the target interval.</summary>
    public readonly long OutputIntervalTicks => _basis switch
    {
        LockBasis.Content => _lockN * _content.Interval,
        LockBasis.Stream => _lockN * _stream.Interval,
        _ => _interval,
    };

    /// <summary>Presentation time from which the next frame can be due (pollers use it to skip
    /// round trips); 0 before the first frame or when any frame may be due.</summary>
    public readonly long NextDuePresented
    {
        get
        {
            if (!_started) return 0;
            if (_basis == LockBasis.Content)
            {
                return _contentAnchor > 0 ? _contentAnchor + _lockN * _content.Interval - _content.Interval / 2 : 0;
            }
            if (_basis == LockBasis.Stream && _anchor > 0)
            {
                return _anchor + _lockN * _stream.Interval - _stream.Interval / 2;
            }
            return _nextDue - _offset - _interval / 8;
        }
    }

    /// <summary>A new source frame presented at <paramref name="presentedTicks"/> was seen;
    /// <paramref name="frames"/> source frames were presented since the previous one seen (a poller
    /// that missed some passes its sequence delta). <paramref name="change"/> says whether it changed
    /// the recorded region. Repeats of the same pts are ignored.</summary>
    public void Observe(long presentedTicks, long nowTicks, int frames = 1, RegionChange change = RegionChange.Unknown)
    {
        if (presentedTicks <= 0 || _stream is null) return;
        if (_lastObserved > 0)
        {
            if (presentedTicks <= _lastObserved) return;
            frames = Math.Max(1, frames);
            long span = presentedTicks - _lastObserved;
            long t = _stream.Interval;
            // A steady stream that presented (or showed us) nothing for over 1.5 intervals.
            if (_stream.Steady && t > 0 && span * 2 > (2L * frames + 1) * t) _gaps++;
            _stream.Add(span / frames, _jitter);
            _seen += frames;
        }
        else
        {
            _seen++;
        }
        _lastObserved = presentedTicks;
        _observedAt = nowTicks;
        if (change != RegionChange.Unknown)
        {
            _contentKnown = true;
            _unchangedBits = (_unchangedBits << 1) | (change == RegionChange.Unchanged ? 1u : 0u);
            if (change == RegionChange.Changed)
            {
                if (_lastChange > 0 && presentedTicks > _lastChange)
                {
                    // Change times sit on stream frames and slip by one: allow 1.5 stream intervals.
                    long floor = Math.Max(_jitter, _stream.Steady ? _stream.Interval * 3 / 2 : 0);
                    _content.Add(presentedTicks - _lastChange, floor);
                }
                _lastChange = presentedTicks;
                _lastChangeAt = nowTicks;
                _changes++;
                _pending = true;
            }
        }
        else if (_contentKnown)
        {
            _pending = true; // no signal for this frame: it may have changed the region
        }
        UpdateLock();
    }

    private void UpdateLock()
    {
        long t = _stream.Interval;
        long tc = _content.Interval;
        // Content lock only when it is slower than the stream (1/4 of recent frames left the region
        // alone, and the change interval is 1.5x the frame interval): otherwise frames we never saw
        // hide changes and the stream lock is the right one.
        if (_contentKnown && _content.Steady && tc > 0 && System.Numerics.BitOperations.PopCount(_unchangedBits) >= 8
            && (!_stream.Steady || t <= 0 || tc * 2 >= t * 3))
        {
            double x = _interval / (tc * ContentRateTolerance);
            int m = Math.Max(1, (int)Math.Ceiling(x - 1e-9));
            _lockN = _basis == LockBasis.Content ? Hold(_lockN, m, x) : m;
            _basis = LockBasis.Content;
            return;
        }
        // x = how many source frames fit in one target interval. A source slower than the target
        // (x under 0.9: damage-driven content that happened to look regular) is never stream-locked:
        // decimating it gains nothing and would hold quick changes back.
        if (_stream.Steady && t > 0)
        {
            double x = _interval / (t * RateTolerance);
            if (x >= 0.9)
            {
                int n = Math.Max(1, (int)Math.Ceiling(x - 1e-9));
                _lockN = _basis == LockBasis.Stream ? Hold(_lockN, n, x) : n;
                _basis = LockBasis.Stream;
                return;
            }
        }
        _lockN = 0;
        _basis = LockBasis.None;
    }

    /// <summary>Hysteresis: a rate right at a boundary (120 Hz at 60 fps) must not flip N on jitter.</summary>
    private static int Hold(int current, int n, double x)
        => current > 0 && n != current && x > current - 1 - 0.05 && x <= current + 0.05 ? current : n;

    /// <summary>True when a frame presented at <paramref name="presentedTicks"/> (0 = unknown, e.g. a
    /// cursor-only change or a region move) should be taken. Call <see cref="Observe"/> for it
    /// first and <see cref="Accept"/> once it was read.</summary>
    public readonly bool IsDue(long presentedTicks, long nowTicks)
    {
        if (!_started) return true;
        long minStamp = _lastStamp + _interval / 2;
        if (presentedTicks > 0 && _contentKnown && !_pending)
        {
            return false; // the region shows what the last taken frame showed
        }
        if (_basis == LockBasis.Content && presentedTicks > 0)
        {
            long tc = _content.Interval;
            if (nowTicks - _lastChangeAt >= _lockN * tc + tc / 2)
            {
                return true; // no newer change came: keep this state
            }
            if (_contentAnchor > 0 && _lastChange <= _contentAnchor)
            {
                return Stamp(presentedTicks, nowTicks, out _) >= minStamp; // pending from a frame with no signal
            }
            if (Stamp(_lastChange, nowTicks, out _) < minStamp) return false;
            if (_contentAnchor <= 0) return true;
            // Changes are counted (a change one stream frame late keeps its place); time decides
            // only when a whole content interval passed with no change seen (a missed one).
            if (_changes - _anchorChanges >= _lockN) return true;
            long k = (_lastChange - _contentAnchor + tc / 2) / tc;
            return k > _lockN;
        }
        if (presentedTicks > 0 && presentedTicks == _lastObserved && nowTicks - _observedAt >= OutputIntervalTicks)
        {
            return true; // nothing newer for a whole output interval: motion stopped, keep the last state
        }
        long stamp = Stamp(presentedTicks, nowTicks, out _);
        if (stamp < minStamp) return false;
        if (_basis == LockBasis.Stream && _anchor > 0 && presentedTicks > _anchor)
        {
            long t = _stream.Interval;
            long k = (presentedTicks - _anchor + t / 2) / t;
            return k >= _lockN;
        }
        return stamp >= _nextDue - _interval / 8;
    }

    /// <summary>Takes a frame and returns its stamp. <paramref name="presentedTicks"/> is the read
    /// content's own presentation time; <paramref name="sourceFrame"/> false keeps the cadence
    /// anchor (the content time is not a source frame's pts).</summary>
    public long Accept(long presentedTicks, long nowTicks, bool sourceFrame = true)
    {
        // Content lock: the frame shows the newest change, which appeared at that change's pts.
        long shown = _basis == LockBasis.Content && _pending && _lastChange > 0
            && presentedTicks > 0 && _lastChange <= presentedTicks ? _lastChange : presentedTicks;
        long stamp;
        bool valid;
        bool wasStarted = _started;
        if (!_started)
        {
            valid = shown > 0;
            if (valid) _offset = nowTicks - shown;
            stamp = nowTicks;
            _anchor = 0;
        }
        else
        {
            stamp = Stamp(shown, nowTicks, out valid);
            if (!valid && shown > 0)
            {
                _offset = nowTicks - shown; // another clock or a jump: re-base
                valid = true;
            }
        }
        if (_lastStamp != long.MinValue)
        {
            stamp = Math.Max(stamp, wasStarted ? _lastStamp + _interval / 2 : _lastStamp + 1);
        }
        if (valid && sourceFrame && presentedTicks > 0) _anchor = presentedTicks;
        if (_pending)
        {
            _contentAnchor = _lastChange;
            _anchorChanges = _changes;
            _pending = false;
        }
        long t = _stream.Interval, tc = _content.Interval;
        _nextDue = _basis switch
        {
            LockBasis.Stream when t > 0 => stamp + _lockN * t - t / 2,
            LockBasis.Content when tc > 0 => stamp + _lockN * tc - tc / 2,
            _ => wasStarted ? Math.Max(_nextDue + _interval, stamp + _interval / 2) : stamp + _interval,
        };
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
