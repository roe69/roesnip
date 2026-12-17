using System;
using System.Globalization;

namespace RoeSnip.Core.Recording;

/// <summary>Per-take pacing numbers for the stop log line: frames emitted, duplicates dropped, the
/// interval between emitted frames' media timestamps (100 ns) with its spread, and the source
/// cadence the capture side reported (<see cref="SourcePacing"/>: frames seen, interval, lock N,
/// gaps over 1.5 source intervals, region content changes, their interval and the lock basis). Intervals over 1.5x the target are counted; a static screen
/// makes long intervals too, so read them with the take's content in mind. Encoder thread only,
/// allocation-free until <see cref="Summary"/>.</summary>
public struct RecordingPacingStats
{
    private readonly int _targetFps;
    private int _emitted;
    private int _duplicates;
    private int _slow;
    private long _last;
    private long _min;
    private long _max;
    private long _sum;
    private double _sumSqMs;
    private SourcePacing _source;

    public RecordingPacingStats(int targetFps)
    {
        _targetFps = Math.Max(1, targetFps);
        _emitted = 0;
        _duplicates = 0;
        _slow = 0;
        _last = 0;
        _min = long.MaxValue;
        _max = 0;
        _sum = 0;
        _sumSqMs = 0;
        _source = default;
    }

    public readonly int Emitted => _emitted;
    public readonly int Duplicates => _duplicates;
    public readonly int SlowIntervals => _slow;

    /// <summary>A frame dropped because it matched the previous one.</summary>
    public void Duplicate() => _duplicates++;

    /// <summary>The source's cadence numbers as of the newest frame (cumulative; the last wins).</summary>
    public void Source(SourcePacing source)
    {
        if (source.FramesSeen > 0) _source = source;
    }

    /// <summary>A frame handed to the file at <paramref name="timestamp100ns"/> (non-decreasing).</summary>
    public void Emit(long timestamp100ns)
    {
        if (_emitted > 0)
        {
            long gap = Math.Max(0, timestamp100ns - _last);
            _min = Math.Min(_min, gap);
            _max = Math.Max(_max, gap);
            _sum += gap;
            double ms = gap / 10_000.0;
            _sumSqMs += ms * ms;
            if (gap * 2 > 3 * (10_000_000L / _targetFps)) _slow++;
        }
        _last = timestamp100ns;
        _emitted++;
    }

    public readonly string Summary()
    {
        var inv = CultureInfo.InvariantCulture;
        string intervals;
        if (_emitted > 1)
        {
            int n = _emitted - 1;
            double avg = _sum / 10_000.0 / n;
            double sd = Math.Sqrt(Math.Max(0, _sumSqMs / n - avg * avg));
            intervals = string.Format(inv, "interval min/avg/max {0:0.0}/{1:0.0}/{2:0.0} ms, sd {3:0.0} ms, {4} over {5:0.0} ms",
                _min / 10_000.0, avg, _max / 10_000.0, sd, _slow, 1.5 * 1000.0 / _targetFps);
        }
        else
        {
            intervals = "no intervals";
        }
        string source;
        if (_source.FramesSeen <= 0)
        {
            source = "source not reported";
        }
        else
        {
            double basisMs = _source.Basis == LockBasis.Content ? _source.ContentIntervalMs : _source.IntervalMs;
            string lockText = _source.LockN > 0 && basisMs > 0
                ? string.Format(inv, "lock every {0}{1} ({2:0.0} fps)", _source.LockN,
                    _source.Basis == LockBasis.Content ? " content change(s)" : "", 1000.0 / (basisMs * _source.LockN))
                : "unlocked";
            source = string.Format(inv, "source {0} frame(s), interval {1:0.00} ms, {2}, {3} gap(s)",
                _source.FramesSeen, _source.IntervalMs, lockText, _source.Gaps);
            source += _source.ContentKnown
                ? string.Format(inv, "; content {0} change(s), interval {1:0.00} ms, lock basis {2}",
                    _source.ContentChanges, _source.ContentIntervalMs,
                    _source.Basis switch { LockBasis.Content => "content", LockBasis.Stream => "stream", _ => "none" })
                : _source.LockN > 0 ? "; content not reported, lock basis stream" : "; content not reported";
            // Grid picks that landed a beat off their grid point (a source frame never arrived).
            if (_source.GridPicks > 0)
            {
                source += string.Format(inv, "; grid {0} picks early/late {1}/{2}",
                    _source.GridPicks, _source.GridEarly, _source.GridLate);
            }
        }
        return $"recording pacing: {_emitted} frame(s) emitted, {_duplicates} duplicate(s) dropped, {intervals} (target {_targetFps} fps); {source}";
    }
}
