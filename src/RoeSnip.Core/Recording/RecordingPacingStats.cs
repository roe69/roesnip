using System;
using System.Globalization;

namespace RoeSnip.Core.Recording;

/// <summary>Per-take pacing numbers for the stop log line: frames emitted, duplicates dropped and
/// the interval between emitted frames' media timestamps (100 ns). Intervals over 1.5x the target
/// are counted; a static screen makes long intervals too, so read them with the take's content in
/// mind. Encoder thread only, allocation-free until <see cref="Summary"/>.</summary>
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
    }

    public readonly int Emitted => _emitted;
    public readonly int Duplicates => _duplicates;
    public readonly int SlowIntervals => _slow;

    /// <summary>A frame dropped because it matched the previous one.</summary>
    public void Duplicate() => _duplicates++;

    /// <summary>A frame handed to the file at <paramref name="timestamp100ns"/> (non-decreasing).</summary>
    public void Emit(long timestamp100ns)
    {
        if (_emitted > 0)
        {
            long gap = Math.Max(0, timestamp100ns - _last);
            _min = Math.Min(_min, gap);
            _max = Math.Max(_max, gap);
            _sum += gap;
            if (gap * 2 > 3 * (10_000_000L / _targetFps)) _slow++;
        }
        _last = timestamp100ns;
        _emitted++;
    }

    public readonly string Summary()
    {
        var inv = CultureInfo.InvariantCulture;
        string intervals = _emitted > 1
            ? string.Format(inv, "interval min/avg/max {0:0.0}/{1:0.0}/{2:0.0} ms, {3} over {4:0.0} ms",
                _min / 10_000.0, _sum / 10_000.0 / (_emitted - 1), _max / 10_000.0, _slow, 1.5 * 1000.0 / _targetFps)
            : "no intervals";
        return $"recording pacing: {_emitted} frame(s) emitted, {_duplicates} duplicate(s) dropped, {intervals} (target {_targetFps} fps)";
    }
}
