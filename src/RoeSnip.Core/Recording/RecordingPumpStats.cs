using System.Globalization;

namespace RoeSnip.Core.Recording;

/// <summary>Per-stage timings of a recording pump (one thread adds), summarised once per take.</summary>
public sealed class RecordingPumpStats
{
    private int _frames;
    private double _readSum, _readMax, _convertSum, _convertMax, _totalSum, _totalMax;

    public void Add(double readbackMs, double convertMs, double totalMs)
    {
        _frames++;
        _readSum += readbackMs;
        _convertSum += convertMs;
        _totalSum += totalMs;
        if (readbackMs > _readMax) _readMax = readbackMs;
        if (convertMs > _convertMax) _convertMax = convertMs;
        if (totalMs > _totalMax) _totalMax = totalMs;
    }

    public int Frames => _frames;

    public string Summary(int dropped)
    {
        int n = System.Math.Max(1, _frames);
        string F(double v) => v.ToString("0.0", CultureInfo.InvariantCulture);
        return $"recording pump: {_frames} frame(s), readback avg/max {F(_readSum / n)}/{F(_readMax)} ms, " +
            $"convert avg/max {F(_convertSum / n)}/{F(_convertMax)} ms, total avg/max {F(_totalSum / n)}/{F(_totalMax)} ms, " +
            $"{dropped} dropped by the channel";
    }
}
