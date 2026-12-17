using System;
using System.Collections.Generic;
using System.IO;
using RoeSnip.Core.Capture;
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

        public Source(double hz, int durationMs, int dropPermille = 0, int seed = 1, double stopAfterMs = double.MaxValue,
            double jitterMs = 1, double holeFromMs = double.MaxValue, double holeToMs = double.MaxValue)
        {
            Period = Ns / hz;
            var rng = new Random(seed);
            for (long i = 1; i * Period < durationMs * (double)Ms; i++)
            {
                if (i * Period > stopAfterMs * Ms) break;
                if (Dropped(i, dropPermille)) continue;
                if (i * Period >= holeFromMs * Ms && i * Period < holeToMs * Ms) continue;
                long pts = (long)Math.Round(i * Period + (rng.NextDouble() * 2 - 1) * jitterMs * Ms);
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
        var src = new Source(hz, 4000, dropPermille: 25, jitterMs: 0.2);
        var s = new PresentedFrameSchedule(fps, Ns);
        var frames = RunEventDriven(src, ref s);

        Assert.Equal(n, s.LockN);
        Assert.InRange(s.SourceIntervalTicks, (long)(src.Period - Ms), (long)(src.Period + Ms));
        // After the warm-up the stamps sit on one fixed grid (whole multiples of its step) and the
        // content advances N frames per emitted frame, one more or less where a frame was never
        // presented (it is taken a beat late and the next one is on time again).
        AssertOnGrid(frames, 40, n * src.Period);
        for (int k = 40; k < frames.Count; k++)
        {
            long step = frames[k].Index - frames[k - 1].Index;
            Assert.True(Math.Abs(step - n) <= 1 || n == 1, $"step {step} after frame {frames[k - 1].Index}");
        }
    }

    /// <summary>From emitted frame <paramref name="from"/> on, the median stamp gap is within 1% of
    /// <paramref name="expectedStep"/> ns and every gap is a whole multiple of it within 2% (the stamps
    /// slew after the source phase by at most 1/256 step per frame). Returns the median gap.</summary>
    private static long AssertOnGrid(List<Emitted> frames, int from, double expectedStep)
    {
        var gaps = new List<long>();
        for (int k = from; k < frames.Count; k++) gaps.Add(frames[k].Stamp - frames[k - 1].Stamp);
        var sorted = new List<long>(gaps);
        sorted.Sort();
        long step = sorted[sorted.Count / 2];
        Assert.InRange((double)step, expectedStep * 0.99, expectedStep * 1.01);
        foreach (long gap in gaps)
        {
            long m = Math.Max(1, (long)Math.Round(gap / (double)step));
            Assert.True(Math.Abs(gap - m * step) <= m * step * 0.02, $"gap {gap} is not a multiple of the grid step {step}");
        }
        return step;
    }

    /// <summary>180 Hz monitor, mutter's limiter drops 20% of the buffers (never two in a row), 60 fps
    /// MP4: every output is 3 source frames after the last (2 or 4 around a missing one), the average
    /// is exactly 3 and the stamps are exactly one 60 fps interval apart.</summary>
    [Fact]
    public void Source180With20PercentDrops_At60_IsAConstantRateGrid()
    {
        var src = new Source(180.0, 5000, dropPermille: 200, jitterMs: 0.2, seed: 3);
        var s = new PresentedFrameSchedule(60, Ns);
        var frames = RunEventDriven(src, ref s);
        Assert.Equal(3, s.LockN);
        Assert.True(s.Pacing.GridPicks > 100);
        const int from = 60;
        for (int k = from; k < frames.Count; k++)
        {
            Assert.InRange(frames[k].Index - frames[k - 1].Index, 2, 4);
            Assert.Equal(Ns / 60, frames[k].Stamp - frames[k - 1].Stamp);
        }
        long shown = frames[^1].Index - frames[from - 1].Index;
        Assert.InRange(shown, 3L * (frames.Count - from) - 1, 3L * (frames.Count - from) + 1);
    }

    /// <summary>144 Hz at 60 fps cannot reach 60: the grid is every 3rd frame (48 fps), also with drops.</summary>
    [Fact]
    public void Source144_At60_IsA48FpsGrid()
    {
        var src = new Source(144.0, 5000, dropPermille: 200, jitterMs: 0.2, seed: 4);
        var s = new PresentedFrameSchedule(60, Ns);
        var frames = RunEventDriven(src, ref s);
        Assert.Equal(3, s.LockN);
        double step = 3 * src.Period;
        const int from = 60;
        for (int k = from; k < frames.Count; k++)
        {
            Assert.InRange(frames[k].Index - frames[k - 1].Index, 2, 4);
            // The stamps follow the source phase in small steps (step/8 at most), never a beat.
            Assert.InRange((double)(frames[k].Stamp - frames[k - 1].Stamp), step * 0.8, step * 1.2);
        }
        double mean = (frames[^1].Stamp - frames[from - 1].Stamp) / (double)(frames.Count - from);
        Assert.InRange(mean, step * 0.995, step * 1.005);
    }

    /// <summary>The source goes silent for 500 ms (under the 2 s that rebuilds the grid): one long
    /// gap of whole grid steps (the previous frame stays on screen), then the same grid resumes.</summary>
    [Fact]
    public void SourceHole_Repeats_ThenResumesOnTheGrid()
    {
        var src = new Source(180.0, 4000, jitterMs: 0.2, seed: 5, holeFromMs: 1500, holeToMs: 2000);
        var s = new PresentedFrameSchedule(60, Ns);
        var frames = RunEventDriven(src, ref s);
        Assert.Equal(3, s.LockN);
        long step = Ns / 60;
        int holes = 0;
        for (int k = 40; k < frames.Count; k++)
        {
            long gap = frames[k].Stamp - frames[k - 1].Stamp;
            Assert.True(gap % step == 0, $"gap {gap} is off the grid");
            if (gap > 2 * step)
            {
                holes++;
                Assert.InRange(gap, 500 * Ms - step, 500 * Ms + 3 * step);
            }
        }
        Assert.Equal(1, holes);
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
        // Motion stops at 501 ms: the final frame is not an Nth frame and nothing newer comes. It is
        // taken and stamped within one step of its own time.
        var src = new Source(hz, 900, stopAfterMs: 501, seed: 5, jitterMs: 0.2);
        var s = new PresentedFrameSchedule(50, Ns);
        var frames = RunPolled(src, ref s, 900);
        Assert.True(s.LockN > 1);
        Assert.Equal(src.Pts[^1], frames[^1].Pts);
        long step = frames[^2].Stamp - frames[^3].Stamp;
        long gap = frames[^1].Stamp - frames[^2].Stamp;
        // On the next grid point, or (older than the last point taken) its own time at least half
        // a target interval after the previous frame.
        Assert.True(gap >= 10 * Ms, $"gap {gap} step {step}");
        long exact = frames[^2].Stamp + frames[^1].Pts - frames[^2].Pts;
        Assert.InRange(frames[^1].Stamp - exact, -step, step);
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
        Assert.EndsWith("; source 720 frame(s), interval 5.56 ms, lock every 4 (45.0 fps), 2 gap(s); content not reported, lock basis stream", stats.Summary());
        stats.Source(new SourcePacing(30, 88.0, 0, 0));
        Assert.EndsWith("; source 30 frame(s), interval 88.00 ms, unlocked, 0 gap(s); content not reported", stats.Summary());
        stats.Source(new SourcePacing(900, 5.5556, 2, 0, 300, 16.6667, LockBasis.Content, true));
        Assert.EndsWith("; source 900 frame(s), interval 5.56 ms, lock every 2 content change(s) (30.0 fps), 0 gap(s); " +
            "content 300 change(s), interval 16.67 ms, lock basis content", stats.Summary());
        stats.Source(new SourcePacing(900, 5.5556, 4, 0, 900, 5.5556, LockBasis.Stream, true));
        Assert.EndsWith("; content 900 change(s), interval 5.56 ms, lock basis stream", stats.Summary());
        stats.Source(new SourcePacing(900, 5.5556, 3, 0, 900, 5.5556, LockBasis.Stream, true, 300, 12, 40));
        Assert.EndsWith("lock basis stream; grid 300 picks early/late 12/40", stats.Summary());
    }

    // ---- Unseen frames and content cadence (the owner's 180 Hz GNOME measurements) ----

    /// <summary>Case A: a window animating on every 180 Hz frame; 30% of the frames never reach the
    /// recorder, in runs of one (the HDR import is slower than a frame). The fundamental still fits,
    /// the lock engages at 4 and holds; a missed 4th frame takes the 5th.</summary>
    [Theory]
    [InlineData(1, RegionChange.Unknown)]
    [InlineData(2, RegionChange.Unknown)]
    [InlineData(1, RegionChange.Changed)]
    [InlineData(3, RegionChange.Changed)]
    public void UnseenFrames_StreamLockHoldsAtFour(int seed, RegionChange flag)
    {
        var rng = new Random(seed);
        double period = Ns / 180.0;
        var unseen = new HashSet<long>();
        var s = new PresentedFrameSchedule(50, Ns);
        var frames = new List<Emitted>();
        bool prevUnseen = false;
        int seen = 0;
        for (long i = 1; i < 900; i++)
        {
            if (!prevUnseen && rng.NextDouble() < 0.3)
            {
                unseen.Add(i);
                prevUnseen = true;
                continue;
            }
            prevUnseen = false;
            long pts = (long)Math.Round(i * period + (rng.NextDouble() * 2 - 1) * 0.2 * Ms);
            long now = pts + 2 * Ms;
            s.Observe(pts, now, 1, flag);
            if (++seen > 100)
            {
                Assert.Equal(LockBasis.Stream, s.Basis);
                Assert.Equal(4, s.LockN);
            }
            if (s.IsDue(pts, now)) frames.Add(new Emitted(s.Accept(pts, now), pts, i));
        }
        Assert.True(unseen.Count > 150);
        Assert.InRange(s.SourceIntervalTicks, (long)(period - 0.2 * Ms), (long)(period + 0.2 * Ms));
        // On the grid: a missing 4th frame is taken one beat late, the next is on time again.
        AssertOnGrid(frames, 30, 4 * period);
        for (int k = 30; k < frames.Count; k++)
        {
            long step = frames[k].Index - frames[k - 1].Index;
            Assert.InRange(step, 3, 5);
        }
    }

    /// <summary>Case B: a 180 Hz stream (the live wallpaper repaints every frame) whose recorded region
    /// changes at 60 Hz, +-1 ms, 5% of the changes a stream frame late. A 50 fps GIF takes every 2nd
    /// change (30 fps, two content steps per frame), a 60 fps MP4 every change.</summary>
    [Theory]
    [InlineData(50, 1)]
    [InlineData(50, 2)]
    [InlineData(50, 3)]
    [InlineData(60, 1)]
    [InlineData(60, 2)]
    public void SixtyHzContentOn180HzStream_EvenContentSteps(int fps, int seed)
    {
        var rng = new Random(seed);
        double period = Ns / 180.0, contentPeriod = Ns / 60.0;
        var changes = new List<double>();
        for (int j = 1; j * contentPeriod < 5000.0 * Ms; j++)
        {
            double t = j * contentPeriod + (rng.NextDouble() * 2 - 1) * Ms;
            if (rng.NextDouble() < 0.05) t += period;
            changes.Add(t);
        }
        changes.Sort();
        var s = new PresentedFrameSchedule(fps, Ns);
        var frames = new List<Emitted>(); // Index = content steps shown so far
        int shown = 0;
        for (long i = 1; i < 900; i++)
        {
            double ideal = i * period;
            int before = shown;
            while (shown < changes.Count && changes[shown] <= ideal) shown++;
            long pts = (long)Math.Round(ideal + (rng.NextDouble() * 2 - 1) * 0.2 * Ms);
            long now = pts + 2 * Ms;
            s.Observe(pts, now, 1, shown > before ? RegionChange.Changed : RegionChange.Unchanged);
            if (s.IsDue(pts, now)) frames.Add(new Emitted(s.Accept(pts, now), pts, shown));
        }
        int m = fps == 50 ? 2 : 1;
        Assert.Equal(LockBasis.Content, s.Basis);
        Assert.Equal(m, s.LockN);
        Assert.InRange(s.ContentIntervalTicks, 15_500_000, 18 * Ms);
        int even = 0, steps = 0;
        for (int k = 25; k < frames.Count; k++)
        {
            steps++;
            if (frames[k].Index - frames[k - 1].Index == m) even++;
            Assert.True(frames[k].Stamp - frames[k - 1].Stamp >= Ns / fps / 2);
        }
        // GIF: every frame two steps. MP4: a late change right after an early one is under half an
        // interval from it and waits for the next (one frame of two steps).
        Assert.True(fps == 50 ? even == steps : even * 100 >= steps * 95, $"{even} of {steps} frames were {m} step(s)");
        // The stamps sit on a grid of m content steps (30 fps for the GIF): every gap is about one
        // step (the stamps follow the content phase in small shifts, never a whole beat).
        if (fps == 50)
        {
            for (int k = 25; k < frames.Count; k++)
            {
                Assert.InRange((double)(frames[k].Stamp - frames[k - 1].Stamp), m * contentPeriod * 0.8, m * contentPeriod * 1.2);
            }
        }
    }

    /// <summary>Case C: a damage-driven stream (only the recorded app paints) at 45-60 Hz, every frame
    /// 3, 4 or 5 vsyncs of a 180 Hz monitor after the last: no cadence, the time grid. No emitted
    /// interval under half the target interval, no change waits over two intervals, no frame skips
    /// more than one change.</summary>
    [Theory]
    [InlineData(50, 1)]
    [InlineData(50, 2)]
    [InlineData(60, 3)]
    public void DamageDrivenIrregularStream_NoPairsNoHoles(int fps, int seed)
    {
        var rng = new Random(seed);
        double period = Ns / 180.0;
        var pts = new List<long>();
        for (long i = 0; i * period < 5000.0 * Ms;)
        {
            i += 3 + rng.Next(3);
            pts.Add((long)Math.Round(i * period + (rng.NextDouble() * 2 - 1) * 0.2 * Ms));
        }
        var s = new PresentedFrameSchedule(fps, Ns);
        var frames = new List<Emitted>(); // Index = position in pts
        for (int n = 0; n < pts.Count; n++)
        {
            long now = pts[n] + 2 * Ms;
            s.Observe(pts[n], now, 1, RegionChange.Changed);
            if (s.IsDue(pts[n], now)) frames.Add(new Emitted(s.Accept(pts[n], now), pts[n], n));
        }
        Assert.NotEqual(LockBasis.Content, s.Basis); // every frame changes it: never slower than the stream
        long interval = Ns / fps;
        for (int k = 1; k < frames.Count; k++)
        {
            Assert.True(frames[k].Stamp - frames[k - 1].Stamp >= interval / 2);
            Assert.True(frames[k].Index - frames[k - 1].Index <= 2);
        }
        int next = 0;
        for (int n = 0; n < pts.Count; n++)
        {
            while (next < frames.Count && frames[next].Index < n) next++;
            if (next < frames.Count) Assert.True(frames[next].Pts - pts[n] <= 2 * interval, $"change {n} waited");
        }
    }

    [Fact]
    public void CadenceEstimator_FitsTheFundamentalThroughSkippedBeats()
    {
        var c = new CadenceEstimator();
        long[] pattern = { 1, 2, 1, 1, 2, 1, 3, 1 }; // beats per delta
        for (int i = 0; i < 24; i++) c.Add(pattern[i % pattern.Length] * 5_555_556 + (i % 3 - 1) * 200_000, 1_500_000);
        Assert.True(c.Steady);
        Assert.InRange(c.Interval, 5_455_556, 5_655_556);

        // 3, 4 or 5 vsyncs at random: multiples of one vsync, but almost never one beat.
        var irregular = new CadenceEstimator();
        var rng = new Random(4);
        for (int i = 0; i < 24; i++) irregular.Add((3 + rng.Next(3)) * 5_555_556, 1_500_000);
        Assert.False(irregular.Steady);
    }

    [Fact]
    public void SpaDamageMeta_ClassifiesTheWatchedRegion()
    {
        var meta = new byte[SpaDamageMeta.RegionSize * 3];
        static void Put(byte[] b, int at, int x, int y, uint w, uint h)
        {
            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(at), x);
            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(at + 4), y);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(at + 8), w);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(at + 12), h);
        }
        Put(meta, 0, 0, 0, 100, 100);
        Put(meta, 16, 2000, 1000, 50, 50);
        // Third entry left zero: the end marker.
        Assert.Equal(RegionChange.Unchanged, SpaDamageMeta.Classify(meta, 500, 500, 600, 400));
        Assert.Equal(RegionChange.Changed, SpaDamageMeta.Classify(meta, 50, 50, 10, 10));
        Assert.Equal(RegionChange.Changed, SpaDamageMeta.Classify(meta, 1900, 900, 101, 101));
        Assert.Equal(RegionChange.Unchanged, SpaDamageMeta.Classify(meta, 1900, 900, 100, 100)); // edges touch only
        Assert.Equal(RegionChange.Unchanged, SpaDamageMeta.Classify(ReadOnlySpan<byte>.Empty, 0, 0, 10, 10));
        // A half-size buffer: damage at buffer (60, 60) is monitor (120, 120).
        Put(meta, 0, 60, 60, 4, 4);
        Assert.Equal(RegionChange.Changed, SpaDamageMeta.Classify(meta, 118, 118, 4, 4, 2.0, 2.0));
        Assert.Equal(RegionChange.Unchanged, SpaDamageMeta.Classify(meta, 60, 60, 4, 4, 2.0, 2.0));
    }

    [Fact]
    public void FrameNoteLog_KeepsTheNewestWhileWatching()
    {
        var log = new FrameNoteLog();
        log.Add(1, ReadOnlySpan<byte>.Empty, true, 100, 100);
        var into = new FrameNote[8];
        Assert.Equal(0, log.Drain(into)); // not watching: nothing kept
        log.Watch(0, 0, 10, 10, 100, 100);
        for (int i = 1; i <= 70; i++) log.Add(i, ReadOnlySpan<byte>.Empty, i % 2 == 0, 100, 100);
        var all = new FrameNote[100];
        int n = log.Drain(all);
        Assert.Equal(64, n);
        Assert.Equal(7, all[0].PresentedNs);
        Assert.Equal(70, all[63].PresentedNs);
        Assert.Equal(RegionChange.Unknown, all[0].Change);
        Assert.Equal(RegionChange.Unchanged, all[1].Change);
        Assert.Equal(0, log.Drain(all));
    }

    [Fact]
    public void FrameNoteLog_CountsSequenceGapsWhileWatching()
    {
        var log = new FrameNoteLog();
        log.Dequeued(5); // not watching: ignored
        log.Watch(0, 0, 10, 10, 100, 100);
        foreach (ulong seq in new ulong[] { 10, 11, 14, 15, 0, 16, 20 }) log.Dequeued(seq);
        Assert.Equal((7L, 5L), log.Buffers); // 12, 13, 17, 18, 19 never dequeued
        log.Watch(5, 5, 10, 10, 100, 100); // moved while watching: counts kept
        Assert.Equal((7L, 5L), log.Buffers);
        log.Stop();
        log.Watch(0, 0, 10, 10, 100, 100); // a new recording starts from zero
        log.Dequeued(40);
        Assert.Equal((1L, 0L), log.Buffers);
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
