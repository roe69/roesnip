using RoeSnip.Core.Capture;
using RoeSnip.Core.Color;
using RoeSnip.Core.Imaging;
using Xunit;

namespace RoeSnip.Core.Tests;

/// <summary>Deferred-pixel frames (the Linux GPU snapshot): the loader runs once, the backing GPU copy
/// is released with the frame, and the pre-mapped overlay image is handed out only for its options.</summary>
public class LazyCapturedFrameTests
{
    private static readonly MonitorInfo Mon = new(0, "T-1", "t", new RectPhysical(0, 0, 2, 1), 96, 96, 1.0, true, 203.0, 1000.0, false);

    private sealed class Backing : IDisposable
    {
        public int Disposed;
        public void Dispose() => Disposed++;
    }

    private static CapturedFrame Lazy(Func<byte[]> loader, Backing backing) =>
        PqBt2020.CreateLazyFrame(loader, 2, 1, Mon, 1000.0, backing);

    [Fact]
    public void LoaderRunsOnceOnFirstRead()
    {
        int runs = 0;
        using var frame = Lazy(() => { runs++; return new byte[16]; }, new Backing());
        Assert.True(frame.IsPending);
        Assert.Equal(0, runs);
        _ = frame.Row(0);
        _ = frame.ReadPixelNits(1, 0);
        Assert.Equal(1, runs);
        Assert.False(frame.IsPending);
    }

    [Fact]
    public void LoadedPixelsAreConvertedToScRgb()
    {
        // PQ 0 (no light) converts to 0 with alpha 1.0.
        using var frame = Lazy(() => new byte[16], new Backing());
        var v = frame.ReadPixelScRgb(0, 0);
        Assert.Equal(0f, v.X);
        Assert.Equal(1f, v.W);
    }

    [Fact]
    public void DisposeReleasesBackingAndBlocksReads()
    {
        var backing = new Backing();
        var frame = Lazy(() => new byte[16], backing);
        frame.Dispose();
        frame.Dispose();
        Assert.Equal(1, backing.Disposed);
        Assert.Throws<ObjectDisposedException>(() => frame.Row(0));
        Assert.False(frame.IsPending);
    }

    [Fact]
    public void PrefetchLoadsInTheBackground()
    {
        using var loaded = new ManualResetEventSlim(false);
        using var frame = Lazy(() => { loaded.Set(); return new byte[16]; }, new Backing());
        frame.Prefetch();
        Assert.True(loaded.Wait(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public void PreviewIsTakenOnceAndOnlyForItsOptions()
    {
        using var frame = Lazy(() => new byte[16], new Backing());
        var image = new SdrImage(2, 1, new byte[8]);
        var opts = new ToneMapOptions(Knee: 0.8);
        frame.SetPreview(image, opts);
        Assert.Null(frame.TakePreview(new ToneMapOptions(Knee: 0.9)));
        Assert.Same(image, SdrImage.FromCapturedFrame(frame, opts));
        Assert.Null(frame.TakePreview(opts));
    }
}
