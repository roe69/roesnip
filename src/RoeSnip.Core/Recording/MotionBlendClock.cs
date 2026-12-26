using System;

namespace RoeSnip.Core.Recording;

/// <summary>One piece of work from <see cref="MotionBlendClock.Step"/>: add the held frame with
/// <see cref="Held"/> and the arriving one with <see cref="Next"/> (shares of the output interval),
/// then, when <see cref="End"/>, close the output frame - write it at <see cref="Stamp"/> if
/// <see cref="Emit"/>, drop it otherwise (nothing changed since the last one).</summary>
public readonly record struct BlendStep(float Held, float Next, bool End, bool Emit, long Stamp);

/// <summary>Turns a source that shows more frames than the recording keeps (a 150 fps game at 50 fps)
/// into exactly the chosen rate without throwing frames away: each output frame is the average of
/// everything on screen during its interval, the picture fading from each source frame to the next
/// over the time between them. The average position of anything moving then advances evenly, also
/// across a hole left by frames the compositor skipped.
/// Picking single frames cannot do this: at 150 or 180 Hz to 50 the picks are unevenly spaced, or
/// the rate has to drop (180 / 4 = 45), and a frame the compositor skipped makes a visible jump.
///
/// <see cref="Active"/> says whether the source is that fast right now; otherwise (typing, a 60 fps
/// video at 60 fps) the caller keeps picking whole frames with <see cref="PresentedFrameSchedule"/>.
/// The rate is the smaller of the median and the mean of the last changes' spacing: the median
/// ignores frames the compositor skipped, the mean is right for 70 fps shown on a 180 Hz screen.
///
/// All times are ticks on the take's stamp clock (presentation time + the schedule's offset). Only
/// the clock lives here: the pixels are blended on each platform's GPU. Not thread-safe,
/// allocation-free after construction.</summary>
public sealed class MotionBlendClock
{
    private const int Window = 24;
    private const int MinSamples = 8;

    private readonly long _interval;
    private readonly long _quiet; // no change for this long: the motion ended
    private readonly long[] _deltas = new long[Window];
    private readonly long[] _sorted = new long[Window];
    private int _count;
    private int _next;
    private long _lastChange;
    private bool _fast;

    private bool _running;
    private long _start;      // start of the open output interval
    private long _cursor;     // blended up to here
    private long _fadeFrom;   // the fade to the arriving frame: from here
    private long _fadeTo;     // to its presentation time, 0 = no frame is arriving
    private bool _mixed;      // the open interval holds more than the held frame
    private bool _heldShown;  // an output frame with only the held frame was written

    public MotionBlendClock(int targetFps, long tickFrequency)
    {
        if (targetFps <= 0) throw new ArgumentOutOfRangeException(nameof(targetFps), targetFps, "targetFps must be positive.");
        if (tickFrequency <= 0) throw new ArgumentOutOfRangeException(nameof(tickFrequency), tickFrequency, "tickFrequency must be positive.");
        _interval = tickFrequency / targetFps;
        _quiet = Math.Max(tickFrequency / 4, 2 * _interval);
        Lag = Math.Max(2 * _interval, tickFrequency / 20);
    }

    /// <summary>How far behind "now" to <see cref="Step"/> when no newer frame has come: long enough
    /// to bridge a few skipped frames. The stamps are explicit, so waiting costs nothing.</summary>
    public long Lag { get; }

    /// <summary>Between <see cref="Begin"/> and <see cref="End"/>.</summary>
    public bool Running => _running;

    /// <summary>Output frames written and source frames that went into them.</summary>
    public int Outputs { get; private set; }
    public int Inputs { get; private set; }

    /// <summary>The take's log line; <paramref name="workMs"/> is the time spent blending.</summary>
    public string Summary(double workMs) => Inputs == 0
        ? "motion blend: not used"
        : string.Format(System.Globalization.CultureInfo.InvariantCulture,
            "motion blend: {0} source frame(s) into {1} output frame(s), {2:0.00} ms per source frame", Inputs, Outputs, workMs / Inputs);

    /// <summary>A source frame that (possibly) changed the recorded region, at its presentation time.</summary>
    public void Observe(long presentedTicks)
    {
        if (presentedTicks <= _lastChange) return;
        long delta = presentedTicks - _lastChange;
        bool first = _lastChange == 0;
        _lastChange = presentedTicks;
        if (first) return;
        if (delta > _quiet)
        {
            _count = 0;
            _next = 0;
            _fast = false;
            return;
        }
        _deltas[_next] = delta;
        _next = (_next + 1) % Window;
        if (_count < Window) _count++;
        if (_count < MinSamples) return;

        long sum = 0;
        for (int i = 0; i < _count; i++)
        {
            sum += _deltas[i];
            _sorted[i] = _deltas[i];
        }
        Array.Sort(_sorted, 0, _count);
        long spacing = Math.Min(_sorted[_count / 2], sum / _count);
        // 10% faster than the target starts blending (60 Hz at 60 fps never does). It stops only when
        // three quarters of the changes are slower: a run of skipped frames is not a slower source.
        _fast = _fast ? _sorted[_count / 4] * 103 <= _interval * 100 : spacing * 110 <= _interval * 100;
    }

    /// <summary>The recorded region changes faster than the target rate as of
    /// <paramref name="nowPresented"/> (now on the presentation clock).</summary>
    public bool Active(long nowPresented) => _fast && nowPresented - _lastChange <= _quiet;

    /// <summary>Starts blending with the frame on screen since <paramref name="shownFrom"/> held;
    /// the first output lands one interval after <paramref name="lastStamp"/> when that is recent.</summary>
    public void Begin(long shownFrom, long lastStamp)
    {
        _start = Math.Max(shownFrom, lastStamp + _interval - _interval / 2);
        _cursor = _start;
        _fadeTo = 0;
        _mixed = false;
        _heldShown = false;
        _running = true;
        Inputs++;
    }

    public void End() => _running = false;

    /// <summary>A new frame, presented at <paramref name="shownFrom"/>: <see cref="Step"/> to that
    /// time fades to it, then the caller makes it the held one with <see cref="Arrived"/>.</summary>
    public void Arrive(long shownFrom)
    {
        _fadeFrom = _cursor;
        _fadeTo = Math.Max(shownFrom, _cursor);
        Inputs++;
    }

    public void Arrived()
    {
        _fadeTo = 0;
        _mixed |= _cursor > _start;
        _heldShown = false;
    }

    /// <summary>Something drawn on top changed (the pointer): the next output is written even though
    /// the held frame is the same.</summary>
    public void Touch() => _heldShown = false;

    /// <summary>The next piece of work up to <paramref name="until"/> (an arriving frame's time while
    /// one is); false when there is none.</summary>
    public bool Step(long until, out BlendStep step)
    {
        step = default;
        bool fading = _fadeTo > 0;
        if (fading) until = _fadeTo;
        if (!_running || until <= _cursor) return false;
        if (!fading && _heldShown && !_mixed && _cursor == _start && until - _start > _interval)
        {
            long skip = (until - _start - 1) / _interval; // a still picture: nothing to write
            _start += skip * _interval;
            _cursor = _start;
        }
        long end = Math.Min(until, _start + _interval);
        double share = (double)(end - _cursor) / _interval;
        double next = fading ? ((end + _cursor) / 2.0 - _fadeFrom) / (_fadeTo - _fadeFrom) : 0;
        float held = (float)(share * (1 - next)), arriving = (float)(share * next);
        _mixed |= fading;
        _cursor = end;
        if (end < _start + _interval)
        {
            step = new BlendStep(held, arriving, false, false, 0);
            return true;
        }
        bool emit = _mixed || !_heldShown;
        // An output stands for the middle of its interval, which keeps it in step with the sound.
        step = new BlendStep(held, arriving, true, emit, _start + _interval / 2);
        if (!_mixed) _heldShown = true;
        if (emit) Outputs++;
        _start += _interval;
        _mixed = false;
        return true;
    }
}
