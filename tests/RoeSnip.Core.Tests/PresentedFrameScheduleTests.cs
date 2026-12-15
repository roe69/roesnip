using System;
using System.Collections.Generic;
using System.IO;
using RoeSnip.Core.Imaging;
using RoeSnip.Core.Recording;
using Xunit;

namespace RoeSnip.Core.Tests;

/// <summary>Recording pacing against simulated compositors. Clock is nanoseconds. Source frame i is
/// on screen from i * period (its content time); its pts carries +-1 ms jitter and it reaches the
/// recorder 1-3 ms later. A recording is smooth when every emitted frame advances the content by the
/// same number of source frames and is stamped exactly as far apart as its pts.</summary>
public class PresentedFrameScheduleTests
{
    private const long Ns = 1_000_000_000;
    private const long Ms = 1_000_000;

    private readonly record struct Emitted(long Stamp, long Pts, long Index);

    private sealed class Source
    {
        public readonly double Period;
        public readonly List<long> Index = new();
        public readonly List<long> Pts = new();
        public readonly List<long> Arrival = new();

        /// <summary>Frame <paramref name="i"/> is never presented (about <paramref name="permille"/>
        /// per thousand, scattered).</summary>
        public static bool Dropped(long i, int permille) => i * 2654435761L % 1000 < permille;

        public Source(double hz, int durationMs, int dropPermille = 0, int seed = 1, double stopAfterMs = double.MaxValue)
        {
            Period = Ns / hz;
            var rng = new Random(seed);
            for (long i = 1; i * Period < durationMs * (double)Ms; i++)
            {
                if (i * Period > stopAfterMs * Ms) break;
                if (Dropped(i, dropPermille)) continue;
                long pts = (long)Math.Round(i * Period + (rng.NextDouble() * 2 - 1) * Ms);
                long arrival = pts + Ms + (long)(rng.NextDouble() * 2 * Ms);
                if (Arrival.Count > 0) arrival = Math.Max(arrival, Arrival[^1]);
                Index.Add(i);
                Pts.Add(pts);
                Arrival.Add(arrival);
            }
        }
    }

    /// <summary>Every frame is offered on arrival (WGC callback, the Linux pump waking on a frame).</summary>
    private static List<Emitted> RunEventDriven(Source src, ref PresentedFrameSchedule s)
    {
        var emitted = new List<Emitted>();
        for (int k = 0; k < src.Pts.Count; k++)
        {
            s.Observe(src.Pts[k], src.Arrival[k]);
            if (s.IsDue(src.Pts[k], src.Arrival[k]))
            {
                emitted.Add(new Emitted(s.Accept(src.Pts[k], src.Arrival[k]), src.Pts[k], src.Index[k]));
            }
        }
        return emitted;
    }

    /// <summary>Polls every ~5.1 ms and sees only the newest frame (the macOS round trip, a
    /// poll-only stream); the sequence delta tells how many frames passed.</summary>
    private static List<Emitted> RunPolled(Source src, ref PresentedFrameSchedule s, int durationMs)
    {
        var emitted = new List<Emitted>();
        int seen = -1, taken = -1, newest = -1, poll = 0;
        for (long t = 0; t < durationMs * Ms; t += 5_080_000 + (poll++ * 7919 % 300_000))
        {
            while (newest + 1 < src.Arrival.Count && src.Arrival[newest + 1] <= t) newest++;
            if (newest < 0 || newest == taken) continue;
            if (newest != seen)
            {
                s.Observe(src.Pts[newest], t, seen < 0 ? 1 : newest - seen);
                seen = newest;
            }
            if (s.IsDue(src.Pts[newest], t))
            {
                emitted.Add(new Emitted(s.Accept(src.Pts[newest], t), src.Pts[newest], src.Index[newest]));
                taken = newest;
            }
        }
        return emitted;
    }

    [Theory]
    [InlineData(60.0, 50, 2)]
    [InlineData(120.0, 50, 3)]
    [InlineData(144.0, 50, 3)]
    [InlineData(180.0, 50, 4)]
    [InlineData(60.0, 30, 2)]
    [InlineData(120.0, 30, 4)]
    [InlineData(144.0, 30, 5)]
    [InlineData(180.0, 30, 6)]
    [InlineData(60.0, 60, 1)]
    [InlineData(120.0, 60, 2)]
    [InlineData(144.0, 60, 3)]
    [InlineData(180.0, 60, 3)]
    public void SteadySource_LocksToEveryNthFrame_WithExactStamps(double hz, int fps, int n)
    {
        var src = new Source(hz, 4000, dropPermille: 25);
        var s = new PresentedFrameSchedule(fps, Ns);
        var frames = RunEventDriven(src, ref s);

        Assert.Equal(n, s.LockN);
        Assert.InRange(s.SourceIntervalTicks, (long)(src.Period - Ms), (long)(src.Period + Ms));
        // Stamp minus pts never changes: every interval is exactly the time the content was on screen.
        for (int k = 1; k < frames.Count; k++)
        {
            Assert.Equal(frames[0].Stamp - frames[0].Pts, frames[k].Stamp - frames[k].Pts);
        }
        // After the warm-up the content advances N frames per emitted frame; more only where the
        // Nth source frame was never presented.
        for (int k = 20; k < frames.Count; k++)
        {
            long step = frames[k].Index - frames[k - 1].Index;
            if (step != n)
            {
                Assert.True(step > n && Source.Dropped(frames[k - 1].Index + n, 25),
                    $"step {step} from frame {frames[k - 1].Index} without a dropped frame");
            }
        }
    }

    [Theory]
    [InlineData(60.0, 2)]
    [InlineData(120.0, 3)]
    [InlineData(144.0, 3)]
    public void PolledSource_StillLocks_AndStepsStayUniform(double hz, int n)
    {
        var src = new Source(hz, 4000, dropPermille: 25, seed: 7);
        var s = new PresentedFrameSchedule(50, Ns);
        var frames = RunPolled(src, ref s, 4000);

        Assert.Equal(n, s.LockN);
        int uniform = 0, steps = 0;
        for (int k = 20; k < frames.Count; k++)
        {
            steps++;
            if (frames[k].Index - frames[k - 1].Index == n) uniform++;
            Assert.True(frames[k].Stamp > frames[k - 1].Stamp);
        }
        Assert.True(uniform * 100 >= steps * 85, $"{uniform} of {steps} steps were N");
    }

    [Fact]
    public void RateChange_ReLocks()
    {
        var s = new PresentedFrameSchedule(50, Ns);
        long t = Ms;
        for (int i = 0; i < 40; i++, t += 16_666_667) s.Observe(t, t + Ms);
        Assert.Equal(2, s.LockN);
        for (int i = 0; i < 40; i++, t += 6_944_444) s.Observe(t, t + Ms);
        Assert.Equal(3, s.LockN);
    }

    [Fact]
    public void DamageDriven_IsUnlocked_AndTakesEveryChangeFarApart()
    {
        // Typing: a change every 30-400 ms. No cadence, so the time grid decides; every change is
        // more than an interval after the last, so each one is taken at its own pts.
        var rng = new Random(3);
        var s = new PresentedFrameSchedule(50, Ns);
        long pts = 10 * Ms;
        var stamps = new List<(long Stamp, long Pts)>();
        for (int i = 0; i < 60; i++)
        {
            pts += (30 + rng.Next(370)) * Ms;
            long now = pts + 2 * Ms;
            s.Observe(pts, now);
            Assert.True(s.IsDue(pts, now));
            stamps.Add((s.Accept(pts, now), pts));
        }
        Assert.Equal(0, s.LockN);
        for (int k = 1; k < stamps.Count; k++)
        {
            Assert.Equal(stamps[k].Pts - stamps[k - 1].Pts, stamps[k].Stamp - stamps[k - 1].Stamp);
        }
    }

    [Fact]
    public void Unlocked_LateFrame_DoesNotBurst()
    {
        // A frame far past its slot must not make the next one due at once (no 5 ms pairs).
        var s = new PresentedFrameSchedule(50, Ns);
        s.Accept(100 * Ms, 101 * Ms);
        Assert.True(s.IsDue(190 * Ms, 191 * Ms));
        s.Accept(190 * Ms, 191 * Ms);
        Assert.False(s.IsDue(196 * Ms, 197 * Ms));
        Assert.True(s.IsDue(208 * Ms, 209 * Ms));
    }

    [Theory]
    [InlineData(144.0)]
    [InlineData(180.0)]
    public void MotionEnd_LastFrameIsTaken_AtItsOwnTime(double hz)
    {
        // Motion stops at 501 ms: the final frame is not an Nth frame and nothing newer comes.
        var src = new Source(hz, 900, stopAfterMs: 501, seed: 5);
        var s = new PresentedFrameSchedule(50, Ns);
        var frames = RunPolled(src, ref s, 900);
        Assert.True(s.LockN > 1);
        Assert.Equal(src.Pts[^1], frames[^1].Pts);
        Assert.Equal(frames[^1].Pts - frames[0].Pts, frames[^1].Stamp - frames[0].Stamp);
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
            "recording pacing: 4 frame(s) emitted, 1 duplicate(s) dropped, interval min/avg/max 20.0/33.3/50.0 ms, sd 12.5 ms, 1 over 30.0 ms (target 50 fps); source not reported",
            stats.Summary());
        stats.Source(new SourcePacing(720, 5.5556, 4, 2));
        Assert.EndsWith("; source 720 frame(s), interval 5.56 ms, lock every 4 (45.0 fps), 2 gap(s)", stats.Summary());
        stats.Source(new SourcePacing(30, 88.0, 0, 0));
        Assert.EndsWith("; source 30 frame(s), interval 88.00 ms, unlocked, 0 gap(s)", stats.Summary());
    }

    [Theory]
    [InlineData(60.0)]
    [InlineData(144.0)]
    [InlineData(180.0)]
    public void GifDelays_DitherWithoutDrift(double hz)
    {
        // 180 Hz at 50 is 22.2 ms per frame: delays must mix 2 and 3 cs with the running total
        // staying near the real elapsed time at every frame (2 cs: the warm-up's grid can take a
        // 16.7 ms gap, which the 2 cs floor rounds up until later frames pay it back).
        var src = new Source(hz, 3000, seed: 11);
        var s = new PresentedFrameSchedule(50, Ns);
        var frames = RunEventDriven(src, ref s);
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
            long end = frames[^1].Stamp - first + 20 * Ms;
            gif.FinalizeAndClose(end);
            gif.Dispose();

            var delays = ReadDelays(File.ReadAllBytes(path));
            Assert.Equal(frames.Count, delays.Count);
            Assert.All(delays, d => Assert.True(d >= 2));
            long sumCs = 0;
            for (int k = 0; k + 1 < frames.Count; k++)
            {
                sumCs += delays[k];
                double realCs = (frames[k + 1].Stamp - first) / 10_000_000.0;
                Assert.InRange((double)sumCs, realCs - 2.0, realCs + 2.0);
            }
            long totalCs = 0;
            foreach (int d in delays) totalCs += d;
            Assert.InRange((double)totalCs, end / 10_000_000.0 - 1.0, end / 10_000_000.0 + 1.0);
            if (hz == 180.0)
            {
                Assert.Contains(2, delays);
                Assert.Contains(3, delays);
            }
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
