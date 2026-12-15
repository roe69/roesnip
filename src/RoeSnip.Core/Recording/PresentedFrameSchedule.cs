using System;

namespace RoeSnip.Core.Recording;

/// <summary>Picks recording frames and stamps them on the SOURCE's presentation clock (when the
/// compositor put the content on screen), not on the poll or callback time. A poll-time stamp moves
/// each frame by up to one source frame plus the poll jitter while the encoder still shows it for the
/// stamped duration: motion judders even when the screen did not (60 Hz source at 50 fps: 16 ms
/// peak-to-peak). With presentation stamps every GIF delay / MP4 duration is the time the content was
/// really on screen.
///
/// Selection is schedule-based on the same clock: a due time advanced by the interval per accepted
/// frame (never a since-last minimum gap, which aliases 60 Hz down to 30 fps). A frame up to 1/8
/// interval early still counts as due, so a source period that divides the interval exactly (60 Hz
/// at 30 fps) does not flip between 1 and 3 periods on timestamp jitter. A polled source whose newest
/// frame stayed early for a whole interval past due (motion stopped just before the slot) takes it
/// anyway so the last state is not lost. The first frame and the first after <see cref="Restart"/>
/// are stamped "now". Stamps strictly increase. Allocation-free.</summary>
public struct PresentedFrameSchedule
{
    private readonly long _interval;
    private long _nextDue;
    private long _lastStamp;
    private bool _started;

    /// <param name="tickFrequency">Ticks per second of the clock both the presented and the now
    /// ticks are on (Stopwatch.Frequency in production).</param>
    public PresentedFrameSchedule(int targetFps, long tickFrequency)
    {
        if (targetFps <= 0) throw new ArgumentOutOfRangeException(nameof(targetFps), targetFps, "targetFps must be positive.");
        if (tickFrequency <= 0) throw new ArgumentOutOfRangeException(nameof(tickFrequency), tickFrequency, "tickFrequency must be positive.");
        _interval = tickFrequency / targetFps;
        _nextDue = 0;
        _lastStamp = long.MinValue;
        _started = false;
    }

    public long IntervalTicks => _interval;

    /// <summary>True when a frame presented at <paramref name="presentedTicks"/> (0 or less =
    /// unknown, use now) should be taken. No side effect: call <see cref="Accept"/> once the frame
    /// was actually read.</summary>
    public readonly bool IsDue(long presentedTicks, long nowTicks)
    {
        if (!_started) return true;
        long t = Presented(presentedTicks, nowTicks);
        return t >= _nextDue - _interval / 8 || nowTicks - _interval >= _nextDue;
    }

    /// <summary>Advances the schedule for a frame that was read and returns its stamp.
    /// <paramref name="presentedTicks"/> is the read content's own presentation time.</summary>
    public long Accept(long presentedTicks, long nowTicks)
    {
        long t = _started ? Presented(presentedTicks, nowTicks) : nowTicks;
        long stamp = _lastStamp == long.MinValue ? t : Math.Max(t, _lastStamp + 1);
        _nextDue = _started ? Math.Max(_nextDue + _interval, t - _interval) : t + _interval;
        _lastStamp = stamp;
        _started = true;
        return stamp;
    }

    /// <summary>Next accepted frame is stamped "now" (call while paused: content presented during
    /// the pause must not land before the pause on the media clock).</summary>
    public void Restart() => _started = false;

    /// <summary>Unknown, future, or older than the last stamp by more than an interval (a source
    /// pts never goes back: that is a clock mismatch) falls back to now.</summary>
    private readonly long Presented(long presentedTicks, long nowTicks)
        => presentedTicks > 0 && presentedTicks <= nowTicks
            && (_lastStamp == long.MinValue || presentedTicks >= _lastStamp - _interval)
            ? presentedTicks
            : nowTicks;
}
