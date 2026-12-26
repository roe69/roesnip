using System;
using System.Collections.Generic;
using System.Linq;
using RoeSnip.Core.Recording;
using Xunit;

namespace RoeSnip.Core.Tests;

public class MotionBlendClockTests
{
    private const long Freq = 1_000_000_000;

    /// <summary>Runs a source whose content is a position moving at constant speed (position = its own
    /// time) and returns each output's stamp and the position it shows.</summary>
    private static List<(long Stamp, double Position, double Weight)> Run(IEnumerable<long> frames, int fps, long flushTo)
    {
        var clock = new MotionBlendClock(fps, Freq);
        var outputs = new List<(long, double, double)>();
        double held = 0, sum = 0, weight = 0;
        void StepTo(long until, double next = 0)
        {
            while (clock.Step(until, out var s))
            {
                sum += held * s.Held + next * s.Next;
                weight += s.Held + s.Next;
                if (!s.End) continue;
                if (s.Emit) outputs.Add((s.Stamp, sum / weight, weight));
                sum = weight = 0;
            }
        }
        foreach (long t in frames)
        {
            clock.Observe(t);
            if (!clock.Active(t)) continue;
            if (!clock.Running)
            {
                clock.Begin(t, 0);
                held = t;
                continue;
            }
            StepTo(t - clock.Lag); // what the recorder does while it waits for a frame
            clock.Arrive(t);
            StepTo(t, t);
            clock.Arrived();
            held = t;
        }
        StepTo(flushTo);
        return outputs;
    }

    private static IEnumerable<long> Source(double hz, double seconds, double vsyncHz = 0, Func<int, bool>? skip = null)
    {
        int n = (int)(hz * seconds);
        long last = 0;
        for (int i = 1; i <= n; i++)
        {
            double t = i / hz;
            if (vsyncHz > 0) t = Math.Ceiling(t * vsyncHz - 1e-6) / vsyncHz;
            long ticks = (long)(t * Freq);
            if (ticks <= last || skip?.Invoke(i) == true) continue;
            last = ticks;
            yield return ticks;
        }
    }

    [Theory]
    [InlineData(150, 0, 50)]
    [InlineData(150, 180, 50)]
    [InlineData(144, 0, 50)]
    [InlineData(180, 0, 50)]
    [InlineData(60, 0, 50)]
    [InlineData(240, 0, 60)]
    [InlineData(165, 0, 30)]
    [InlineData(97, 144, 60)]
    public void Every_rate_comes_out_at_exactly_the_target_with_even_motion(double hz, double vsync, int fps)
    {
        long end = 3 * Freq;
        var o = Run(Source(hz, 3, vsync), fps, end);
        o = o.Take(o.Count - 3).ToList(); // the flush holds the last frame
        Assert.InRange(o.Count, fps * 27 / 10, fps * 3);
        long t = Freq / fps;
        for (int i = 1; i < o.Count; i++)
        {
            Assert.Equal(t, o[i].Stamp - o[i - 1].Stamp);
            double step = (o[i].Position - o[i - 1].Position) / t;
            Assert.InRange(step, 0.99, 1.01);
            Assert.Equal(1.0, o[i].Weight, 3);
        }
    }

    [Theory]
    [InlineData(180, 3)]
    [InlineData(60, 4)]
    public void Frames_the_compositor_skipped_move_the_picture_less_than_picking_does(double hz, int oneIn)
    {
        // Recorded at 50 fps with frames missing at random.
        var random = new Random(5);
        var frames = Source(hz, 3, 0, _ => random.Next(oneIn) == 0).ToList();
        var blended = Run(frames, 50, 3 * Freq).SkipLast(3).Select(o => ((double)o.Stamp, o.Position)).ToList();

        var schedule = new PresentedFrameSchedule(50, Freq);
        var picked = new List<(double, double)>();
        foreach (long t in frames)
        {
            schedule.Observe(t, t);
            if (schedule.IsDue(t, t)) picked.Add((schedule.Accept(t, t), t));
        }
        double pickedError = Unevenness(picked.Skip(10).ToList()), blendedError = Unevenness(blended);
        Assert.True(blendedError * 2 < pickedError, $"blended {blendedError:0.000}, picked {pickedError:0.000}");
    }

    /// <summary>Spread of the shown speed (1 = real speed) between consecutive frames.</summary>
    private static double Unevenness(List<(double Stamp, double Position)> f)
    {
        var speeds = f.Zip(f.Skip(1), (a, b) => (b.Position - a.Position) / (b.Stamp - a.Stamp)).ToList();
        double mean = speeds.Average();
        return Math.Sqrt(speeds.Average(s => (s - mean) * (s - mean)));
    }

    [Theory]
    [InlineData(30)]
    [InlineData(24)]
    [InlineData(50)]
    [InlineData(37)]
    public void A_gif_frame_shows_the_average_of_exactly_the_time_it_is_on_screen(int fps)
    {
        const long Cs = Freq / 100, Origin = 12_345_678;
        var clock = new MotionBlendClock(fps, Freq, Cs);
        var outputs = new List<(long Stamp, double Position)>();
        double held = 0, sum = 0, weight = 0;
        foreach (long t in Source(150, 3))
        {
            clock.Observe(t);
            if (!clock.Active(t)) continue;
            if (!clock.Running)
            {
                clock.Begin(t, 0, Origin);
                held = t;
                continue;
            }
            clock.Arrive(t);
            while (clock.Step(t, out var s))
            {
                sum += held * s.Held + (double)t * s.Next;
                weight += s.Held + s.Next;
                if (!s.End) continue;
                outputs.Add((s.Stamp, sum / weight));
                sum = weight = 0;
            }
            clock.Arrived();
            held = t;
        }
        Assert.InRange(outputs.Count, fps * 27 / 10, fps * 3);
        double lead = 0;
        for (int i = 1; i + 1 < outputs.Count; i++)
        {
            Assert.Equal(0, (outputs[i].Stamp - Origin) % Cs);
            double shown = outputs[i + 1].Stamp - outputs[i].Stamp;
            Assert.InRange(shown, (double)Freq / fps - Cs, (double)Freq / fps + Cs);
            double offset = outputs[i].Stamp + shown / 2 - outputs[i].Position; // constant = perfectly even
            if (i == 1) lead = offset; // the first one starts between two source frames
            Assert.InRange(offset - lead, -Cs / 50.0, Cs / 50.0);
        }
    }

    [Fact]
    public void A_very_slow_recording_keeps_whole_frames()
    {
        var clock = new MotionBlendClock(MotionBlendClock.MinFps - 1, Freq);
        foreach (long t in Source(150, 1))
        {
            clock.Observe(t);
            Assert.False(clock.Active(t));
        }
    }

    [Theory]
    [InlineData(60, 60)]
    [InlineData(59.94, 60)]
    [InlineData(30, 60)]
    [InlineData(50, 50)]
    [InlineData(24, 50)]
    public void A_source_not_faster_than_the_target_is_never_blended(double hz, int fps)
    {
        var clock = new MotionBlendClock(fps, Freq);
        foreach (long t in Source(hz, 3, 180))
        {
            clock.Observe(t);
            Assert.False(clock.Active(t));
        }
    }

    [Fact]
    public void A_source_that_slows_down_goes_back_to_whole_frames()
    {
        var clock = new MotionBlendClock(60, Freq);
        long last = 0;
        foreach (long t in Source(144, 1)) clock.Observe(last = t);
        Assert.True(clock.Active(last));
        for (int i = 0; i < 24; i++) clock.Observe(last += Freq / 30);
        Assert.False(clock.Active(last));
    }

    [Fact]
    public void Skipped_frames_do_not_hide_a_60_hz_source_from_a_50_fps_take()
    {
        var clock = new MotionBlendClock(50, Freq);
        long last = 0;
        foreach (long t in Source(60, 3, 0, i => i % 5 == 0)) clock.Observe(last = t); // 48 a second arrive
        Assert.True(clock.Active(last));
    }

    [Fact]
    public void When_motion_stops_the_last_frame_is_written_once_unblended()
    {
        var o = Run(Source(180, 1), 50, 5 * Freq);
        double final = Source(180, 1).Last();
        Assert.Equal(final, o[^1].Position, 1.0);
        Assert.NotEqual(final, o[^2].Position, 1.0);
        Assert.InRange(o[^1].Stamp, final - Freq / 25, final + Freq / 20);
    }

    [Fact]
    public void Quiet_spells_and_touches_behave()
    {
        var clock = new MotionBlendClock(50, Freq);
        long last = 0;
        foreach (long t in Source(180, 1)) clock.Observe(last = t);
        Assert.True(clock.Active(last));
        Assert.False(clock.Active(last + Freq));
        clock.Observe(last + Freq);
        Assert.False(clock.Active(last + Freq));

        clock.Begin(0, long.MinValue / 2);
        Assert.True(clock.Step(Freq / 50, out var s) && s.Emit);
        Assert.True(clock.Step(Freq / 25, out s) && s is { End: true, Emit: false });
        clock.Touch();
        Assert.True(clock.Step(3 * Freq / 50, out s) && s.Emit);
    }
}
