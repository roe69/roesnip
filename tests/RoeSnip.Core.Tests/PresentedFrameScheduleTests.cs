using System;
using System.Collections.Generic;
using System.IO;
using RoeSnip.Core.Imaging;
using RoeSnip.Core.Recording;
using Xunit;

namespace RoeSnip.Core.Tests;

/// <summary>Recording pacing: a polled source taking the newest frame of a compositor running at
/// 60/120/144 Hz. Clock is nanoseconds. A frame's "content time" is its presentation time (pts); the
/// recording is smooth when every emitted frame's stamp minus the first equals its pts minus the
/// first, i.e. each frame is shown for exactly as long as it was on screen.</summary>
public class PresentedFrameScheduleTests
{
    private const long Ns = 1_000_000_000;

    /// <summary>Polls every ~5.1 ms (Thread.Sleep(5) plus deterministic jitter) for
    /// <paramref name="durationMs"/>; a new source frame every 1/hz s (pts jitter optional).
    /// <paramref name="presentedStamps"/> false = the old behaviour: RecordingSchedule on the poll
    /// time, stamped with the poll time.</summary>
    private static List<(long Stamp, long Pts)> Simulate(double hz, int fps, bool presentedStamps,
        int durationMs = 3000, long ptsJitterNs = 0, double? stopAfterMs = null)
    {
        double period = Ns / hz;
        var presented = new PresentedFrameSchedule(fps, Ns);
        var old = new RecordingSchedule(fps, Ns);
        var emitted = new List<(long, long)>();
        long lastSeq = -1;
        long t = 1_000_000;
        int i = 0;
        while (t < durationMs * 1_000_000L)
        {
            long seq = (long)(t / period);
            if (stopAfterMs is double stop) seq = Math.Min(seq, (long)(stop * 1_000_000 / period));
            long jitter = -((seq * 7919) % 3) * ptsJitterNs; // a pts is never after its arrival
            long pts = (long)Math.Round(seq * period) + jitter;
            if (seq != lastSeq)
            {
                if (presentedStamps)
                {
                    if (presented.IsDue(pts, t))
                    {
                        emitted.Add((presented.Accept(pts, t), pts));
                        lastSeq = seq;
                    }
                }
                else if (old.ShouldAccept(t))
                {
                    emitted.Add((t, pts));
                    lastSeq = seq;
                }
            }
            t += 5_080_000 + (i++ * 7919 % 300_000);
        }
        return emitted;
    }

    /// <summary>Largest minus smallest (stamp offset - pts offset) over frames 2.., in ms. The first
    /// frame is stamped "now" by design, so offsets are taken from the second.</summary>
    private static double TimingErrorMs(List<(long Stamp, long Pts)> frames)
    {
        double min = double.MaxValue, max = double.MinValue;
        for (int k = 1; k < frames.Count; k++)
        {
            double e = (frames[k].Stamp - frames[1].Stamp) - (frames[k].Pts - frames[1].Pts);
            min = Math.Min(min, e);
            max = Math.Max(max, e);
        }
        return (max - min) / 1e6;
    }

    [Theory]
    [InlineData(60.0, 50)]
    [InlineData(120.0, 50)]
    [InlineData(144.0, 50)]
    [InlineData(60.0, 30)]
    [InlineData(120.0, 30)]
    [InlineData(144.0, 30)]
    [InlineData(60.0, 60)]
    [InlineData(120.0, 60)]
    [InlineData(144.0, 60)]
    public void PresentedStamps_MatchTheContent_AndHoldTheRate(double hz, int fps)
    {
        var frames = Simulate(hz, fps, presentedStamps: true);
        Assert.Equal(0.0, TimingErrorMs(frames), 3);
        int max = (int)Math.Min(hz, fps) * 3 + 1;
        Assert.InRange(frames.Count, (int)(max * 0.9), max);
        for (int k = 1; k < frames.Count; k++) Assert.True(frames[k].Stamp > frames[k - 1].Stamp);
    }

    [Fact]
    public void PollTimeStamps_JudderByUpToAFrame()
    {
        // The flaw this schedule fixes: 60 Hz content at 50 fps stamped with the poll time is off by
        // up to a whole source frame, so motion steps unevenly though the screen was smooth.
        Assert.True(TimingErrorMs(Simulate(60.0, 50, presentedStamps: false)) > 10.0);
        Assert.True(TimingErrorMs(Simulate(144.0, 50, presentedStamps: false)) > 4.0);
    }

    [Theory]
    [InlineData(60.0, 30, 33.333)]
    [InlineData(120.0, 60, 16.667)]
    [InlineData(120.0, 30, 33.333)]
    public void ExactDivisor_PicksEveryNthFrame_DespitePtsJitter(double hz, int fps, double intervalMs)
    {
        var frames = Simulate(hz, fps, presentedStamps: true, ptsJitterNs: 200_000);
        for (int k = 2; k < frames.Count; k++)
        {
            Assert.InRange((frames[k].Pts - frames[k - 1].Pts) / 1e6, intervalMs - 0.5, intervalMs + 0.5);
        }
    }

    [Fact]
    public void DamageOnly_LastFrameBeforeTheSlot_IsStillEmitted_AtItsOwnTime()
    {
        // 144 Hz motion that stops at 101 ms: the final frame lands before its 50 fps slot and no
        // newer frame ever comes. It must still be recorded, stamped when it was presented.
        var frames = Simulate(144.0, 50, presentedStamps: true, durationMs: 400, stopAfterMs: 101);
        long lastPts = (long)Math.Round((long)(101 * 1_000_000 / (Ns / 144.0)) * (Ns / 144.0));
        Assert.Equal(lastPts, frames[^1].Pts);
        Assert.Equal(frames[^1].Stamp - frames[1].Stamp, frames[^1].Pts - frames[1].Pts);
    }

    [Fact]
    public void Restart_StampsNow_AndStaysIncreasing()
    {
        var s = new PresentedFrameSchedule(50, Ns);
        long a = s.Accept(5 * Ns, 5 * Ns);
        s.Restart();
        // Content presented during the pause must not be stamped before the resume.
        Assert.True(s.IsDue(5 * Ns + 1, 9 * Ns));
        long b = s.Accept(5 * Ns + 1, 9 * Ns);
        Assert.Equal(9 * Ns, b);
        Assert.True(b > a);
        // A pts that is not newer than the last stamp still advances.
        Assert.True(s.Accept(8 * Ns, 10 * Ns) > b);
    }

    [Fact]
    public void UnknownOrFuturePts_FallsBackToNow()
    {
        var s = new PresentedFrameSchedule(50, Ns);
        s.Accept(0, Ns);
        Assert.Equal(2 * Ns, s.Accept(0, 2 * Ns));
        Assert.Equal(3 * Ns, s.Accept(4 * Ns, 3 * Ns));
        // A pts far behind the last stamp is another clock, not old content.
        Assert.Equal(4 * Ns, s.Accept(Ns, 4 * Ns));
    }

    [Fact]
    public void PacingStats_Summary()
    {
        var stats = new RecordingPacingStats(50);
        stats.Emit(0);
        stats.Emit(200_000);   // 20 ms
        stats.Duplicate();
        stats.Emit(500_000);   // 30 ms: over 1.5x 20 ms? no, equal is not over
        stats.Emit(1_000_000); // 50 ms: over
        Assert.Equal(4, stats.Emitted);
        Assert.Equal(1, stats.Duplicates);
        Assert.Equal(1, stats.SlowIntervals);
        Assert.Equal(
            "recording pacing: 4 frame(s) emitted, 1 duplicate(s) dropped, interval min/avg/max 20.0/33.3/50.0 ms, 1 over 30.0 ms (target 50 fps)",
            stats.Summary());
    }

    [Theory]
    [InlineData(60.0)]
    [InlineData(120.0)]
    [InlineData(144.0)]
    public void GifDelays_CarryTheRemainder_SoTheTotalMatches(double hz)
    {
        var frames = Simulate(hz, 50, presentedStamps: true, durationMs: 2000);
        string path = Path.Combine(Path.GetTempPath(), $"roesnip-pacing-{Guid.NewGuid():N}.gif");
        try
        {
            var black = Solid(0);
            var white = Solid(255);
            var gif = GifEncoder.Create(path, 4, 4, Ns);
            long first = frames[0].Stamp;
            for (int k = 0; k < frames.Count; k++)
            {
                Assert.True(gif.AddFrame(k % 2 == 0 ? black : white, frames[k].Stamp - first));
            }
            long end = frames[^1].Stamp - first + 20_000_000;
            gif.FinalizeAndClose(end);
            gif.Dispose();

            var delays = ReadDelays(File.ReadAllBytes(path));
            Assert.Equal(frames.Count, delays.Count);
            Assert.All(delays, d => Assert.True(d >= 2));
            int sum = 0;
            foreach (int d in delays) sum += d;
            Assert.InRange((double)sum, end / 10_000_000.0 - 1, end / 10_000_000.0 + 1);
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static SdrImage Solid(byte v)
    {
        var px = new byte[4 * 4 * 4];
        for (int k = 0; k < px.Length; k += 4)
        {
            px[k] = v;
            px[k + 1] = v;
            px[k + 2] = v;
            px[k + 3] = 255;
        }
        return new SdrImage(4, 4, px);
    }

    /// <summary>GCE delays in file order (header has no GCT: this encoder writes LCTs only).</summary>
    private static List<int> ReadDelays(byte[] gif)
    {
        var delays = new List<int>();
        int pos = 13;
        while (pos < gif.Length && gif[pos] != 0x3B)
        {
            if (gif[pos] == 0x21)
            {
                if (gif[pos + 1] == 0xF9) delays.Add(gif[pos + 4] | (gif[pos + 5] << 8));
                pos = SkipSubBlocks(gif, pos + 2);
            }
            else if (gif[pos] == 0x2C)
            {
                byte packed = gif[pos + 9];
                pos += 10;
                if ((packed & 0x80) != 0) pos += 3 * (1 << ((packed & 0x07) + 1));
                pos = SkipSubBlocks(gif, pos + 1); // LZW minimum code size, then the data
            }
            else
            {
                throw new InvalidDataException($"Unexpected marker 0x{gif[pos]:X2} at {pos}");
            }
        }
        return delays;
    }

    private static int SkipSubBlocks(byte[] gif, int pos)
    {
        while (gif[pos] != 0x00) pos += 1 + gif[pos];
        return pos + 1;
    }
}
