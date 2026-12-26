using System;
using System.IO;
using System.Linq;
using RoeSnip.Core.Imaging;
using RoeSnip.Core.Recording;
using RoeSnip.Core.Recording.Gif;
using Xunit;

namespace RoeSnip.Core.Tests;

public class RecordingRangesTests
{
    [Fact]
    public void Slider_stops_cover_every_rate_to_60_and_the_common_ones_above()
    {
        var mp4 = FpsSteps.Between(1, 360);
        Assert.Equal(Enumerable.Range(1, 60), mp4.Take(60));
        Assert.Equal(360, mp4[^1]);
        Assert.Equal(mp4.OrderBy(f => f).Distinct(), mp4);
        foreach (int f in new[] { 72, 75, 90, 100, 120, 144, 165, 240 }) Assert.Equal(f, mp4[FpsSteps.IndexOf(mp4, f)]);
        Assert.Equal(144, mp4[FpsSteps.IndexOf(mp4, 143)]);
        Assert.Equal(Enumerable.Range(1, 50), FpsSteps.Between(1, 50));
    }

    [Theory]
    [InlineData(1920, 1080, false, 1920, 1080)]
    [InlineData(4096, 2304, false, 4096, 2304)]
    [InlineData(5120, 1440, true, 4096, 1152)]
    [InlineData(7680, 4320, true, 4096, 2304)]
    [InlineData(1440, 2560, true, 1296, 2304)]
    public void Too_large_for_h264_is_scaled_in_shape(int w, int h, bool needs, int fw, int fh)
    {
        Assert.Equal(needs, H264Limits.NeedsFit(w, h, out int a, out int b));
        Assert.Equal((fw, fh), (a, b));
    }

    [Fact]
    public void Gif_frames_encoded_side_by_side_come_out_in_order_with_their_own_delays()
    {
        const int W = 320, H = 200;
        string path = Path.Combine(Path.GetTempPath(), $"roesnip-gif-order-{Guid.NewGuid():N}.gif");
        try
        {
            var random = new Random(3);
            var pixels = new byte[W * H * 4];
            using (var encoder = GifEncoder.Create(path, W, H, 100, GifSizePresets.ForPreset(GifSizePreset.Quality)))
            {
                long t = 0;
                for (int i = 0; i < 60; i++)
                {
                    random.NextBytes(pixels); // the caller reuses its buffer at once
                    Assert.True(encoder.AddFrame(new SdrImage(W, H, pixels), t));
                    t += 2 + i % 5;
                }
                encoder.FinalizeAndClose(t);
            }
            byte[] file = File.ReadAllBytes(path);
            int frame = 0;
            for (int at = 13 + 19; file[at] != 0x3B; frame++)
            {
                Assert.Equal(0x21, file[at]);
                Assert.Equal(2 + frame % 5, file[at + 4] | (file[at + 5] << 8));
                int packed = file[at + 8 + 9]; // graphic control (8), image descriptor (10)
                at += 18 + (3 << ((packed & 7) + 1));
                at++;
                while (file[at] != 0) at += file[at] + 1;
                at++;
            }
            Assert.Equal(60, frame);
        }
        finally
        {
            File.Delete(path);
        }
    }
}
