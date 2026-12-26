using System;

namespace RoeSnip.Core.Recording;

/// <summary>Source cadence numbers for the pacing log line, carried on each queued frame.
/// <see cref="LockN"/> 0 = no steady cadence (time-grid fallback); with <see cref="Basis"/> Content
/// it counts region content changes, else stream frames. <see cref="ContentKnown"/> false = the
/// source reports no region-change signal.</summary>
public readonly record struct SourcePacing(int FramesSeen, double IntervalMs, int LockN, int Gaps,
    int ContentChanges = 0, double ContentIntervalMs = 0, LockBasis Basis = LockBasis.None, bool ContentKnown = false,
    int GridPicks = 0, int GridEarly = 0, int GridLate = 0);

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
/// Locked output is a fixed grid anchored to the source's phase: anchor + k * N * interval (anchor =
/// the frame that started the lock; the step snaps to the target interval when within 1%). Each
/// output is the frame nearest a grid point (stream: the first frame at or after grid - T/2, so a
/// missing frame is taken one beat late; never more than half a step away, else the point is a
/// hole the previous frame fills) and is stamped with the GRID time, so the file is constant frame
/// rate and never drifts. The grid is rebuilt when N or the fitted interval changes, after a
/// pause, an off-grid take or a 2 s source hole. On-phase picks nudge the grid's pts anchor so a
/// slightly wrong fit cannot walk off the source phase; the stamps follow only once it has moved
/// step/32 (a 59.94 Hz source on a 60 fps grid), slewing, so audio stays in sync.
///
/// No steady cadence (typing, bursts): a time grid on the same clock - a due time advanced by the
/// interval per taken frame, a frame up to 1/8 interval early counts as due. In every mode an
/// emitted interval is at least half the target interval. The newest frame is taken once nothing
/// newer came for a whole output interval (motion stopped: the final state is not lost), stamped no
/// earlier than that half interval after the last.
///
/// Unlocked stamps are pts + offset, the offset fixed when the take starts or resumes (<see cref="Restart"/>)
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
    private long _origin;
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
    private bool _gridValid;
    private LockBasis _gridBasis;
    private int _gridN;
    private long _gridBase;       // basis interval the grid was built on
    private long _gridStep;       // N * basis interval, or the target interval when within 1%
    private long _gridPts;        // pts of grid point 0 (nudged toward on-phase picks)
    private long _gridStamp;      // stamp of grid point 0
    private long _gridK;          // last grid point taken
    private int _gridPicks;
    private int _gridEarly;
    private int _gridLate;
    private long _gridDrift;      // pts anchor movement not yet applied to the stamps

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
        _origin = 0;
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
        _gridValid = false;
        _gridBasis = LockBasis.None;
        _gridN = 0;
        _gridBase = 0;
        _gridStep = 0;
        _gridPts = 0;
        _gridStamp = 0;
        _gridK = 0;
        _gridPicks = 0;
        _gridEarly = 0;
        _gridLate = 0;
        _gridDrift = 0;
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
        _changes, ContentIntervalTicks * 1000.0 / _freq, _basis, _contentKnown, _gridPicks, _gridEarly, _gridLate);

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
            if (_gridValid && _basis == LockBasis.Stream)
            {
                return _gridPts + (_gridK + 1) * _gridStep - _gridBase / 2;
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
            if (span > 2 * _freq) _gridValid = false; // a long hole: the phase may have changed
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
        ComputeLock();
        if (!_gridValid) return;
        long basis = _basis == LockBasis.Content ? _content.Interval : _stream.Interval;
        long pct = _basis == LockBasis.Content ? 10 : 5; // fits wander a little: only a real change rebuilds
        if (_basis != _gridBasis || _lockN != _gridN || Math.Abs(basis - _gridBase) * 100 > _gridBase * pct)
        {
            _gridValid = false;
        }
    }

    private void ComputeLock()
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
        if (_gridValid && _basis == LockBasis.Stream && presentedTicks > 0)
        {
            long k = GridSlot(presentedTicks);
            return k > _gridK && presentedTicks >= _gridPts + k * _gridStep - _gridBase / 2;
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
        bool onGrid = _gridValid && _started && sourceFrame && shown > 0 && _basis == _gridBasis && _lockN == _gridN
            && GridSlot(shown) > _gridK // a frame older than the last point taken re-anchors
            && Math.Abs(_gridStamp + GridSlot(shown) * _gridStep - (shown + _offset)) <= 2 * _gridStep + _interval;
        if (onGrid)
        {
            stamp = GridTake(shown);
            valid = true;
        }
        else if (!_started)
        {
            _gridValid = false;
            valid = shown > 0;
            if (valid) _offset = nowTicks - shown;
            stamp = nowTicks;
            _anchor = 0;
        }
        else
        {
            _gridValid = false;
            stamp = Stamp(shown, nowTicks, out valid);
            if (!valid && shown > 0)
            {
                _offset = nowTicks - shown; // another clock or a jump: re-base
                valid = true;
            }
        }
        if (!onGrid && _lastStamp != long.MinValue)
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
        if (!onGrid && valid && sourceFrame && shown > 0 && _lockN > 0)
        {
            long basis = _basis == LockBasis.Content ? tc : t;
            if (basis > 0)
            {
                long raw = _lockN * basis;
                _gridValid = true;
                _gridBasis = _basis;
                _gridN = _lockN;
                _gridBase = basis;
                _gridStep = Math.Abs(raw - _interval) * 100 <= _interval ? _interval : raw;
                _gridPts = shown;
                _gridStamp = stamp;
                _gridK = 0;
                _gridDrift = 0;
            }
        }
        _lastStamp = stamp;
        if (!wasStarted) _origin = stamp;
        _started = true;
        return stamp;
    }

    /// <summary>Grid point nearest <paramref name="pts"/>; a frame up to a quarter beat past the
    /// half-step mark still counts for the earlier point (a late pick must not flip to the next
    /// point on timing noise).</summary>
    private readonly long GridSlot(long pts)
    {
        long x = pts - _gridPts + _gridStep / 2 - _gridBase / 4;
        return x >= 0 ? x / _gridStep : -((-x + _gridStep - 1) / _gridStep);
    }

    /// <summary>Takes the grid point of <paramref name="pts"/> (never one already taken), returns its stamp.</summary>
    private long GridTake(long pts)
    {
        long k = Math.Max(GridSlot(pts), _gridK + 1);
        long r = pts - (_gridPts + k * _gridStep);
        long half = _gridBase / 2;
        if (r < -half) _gridEarly++;
        else if (r > half) _gridLate++;
        else
        {
            // Follow the source phase; once it has walked step/32 from where the stamps assume it
            // (a 59.94 Hz source on a 60 fps grid) the stamps slew after it, at most step/256 per
            // pick, so audio stays in sync and the spacing never jumps.
            _gridPts += r / 4;
            _gridDrift += r / 4;
            if (Math.Abs(_gridDrift) > _gridStep / 32)
            {
                long c = Math.Clamp(_gridDrift, -_gridStep / 256, _gridStep / 256);
                _gridStamp += c;
                _gridDrift -= c;
            }
        }
        _gridPicks++;
        _gridK = k;
        return _gridStamp + k * _gridStep;
    }

    /// <summary>False before the first frame and after <see cref="Restart"/>.</summary>
    public readonly bool Started => _started;

    /// <summary>Stamp clock minus presentation clock, fixed when the take starts or resumes.</summary>
    public readonly long Offset => _offset;

    public readonly long LastStamp => _lastStamp;

    /// <summary>Stamp of the first frame since the take started or resumed.</summary>
    public readonly long Origin => _origin;

    /// <summary>A blended frame (<see cref="MotionBlendClock"/>) was written at <paramref name="stamp"/>:
    /// picking continues after it, on a fresh grid.</summary>
    public void NoteBlended(long stamp)
    {
        _lastStamp = Math.Max(_lastStamp, stamp);
        _nextDue = _lastStamp + _interval;
        _gridValid = false;
        _anchor = 0;
        _contentAnchor = 0;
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
