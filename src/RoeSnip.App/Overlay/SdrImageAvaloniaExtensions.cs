using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using RoeSnip.Core.Imaging;

namespace RoeSnip.App.Overlay;

/// <summary>The Core/UI seam: converts the portable BGRA8 SdrImage into an
/// Avalonia WriteableBitmap for on-screen display. The exact mirror of the WPF app's removed
/// SdrImage.ToBitmapSource() - it lives here, not in Core, because Core has zero UI deps.</summary>
public static class SdrImageAvaloniaExtensions
{
    public static WriteableBitmap ToAvaloniaBitmap(this SdrImage image)
    {
        var wb = new WriteableBitmap(
            new PixelSize(image.Width, image.Height), new Vector(96, 96),
            PixelFormat.Bgra8888, AlphaFormat.Unpremul);
        using var fb = wb.Lock();
        // Row-by-row copy, not one bulk copy: ILockedFramebuffer.RowBytes is an Avalonia/backend
        // implementation detail and is not guaranteed to equal SdrImage.Stride, even though both
        // happen to be Width*4 today.
        for (int y = 0; y < image.Height; y++)
        {
            System.Runtime.InteropServices.Marshal.Copy(
                image.Pixels, y * image.Stride, fb.Address + y * fb.RowBytes, image.Stride);
        }
        return wb;
    }

    /// <summary>Immutable copy for display, uploaded to the GPU once. Premul: capture pixels are
    /// opaque, so the bytes are the same and Skia skips the unpremultiply pass on upload.</summary>
    public static Bitmap ToDisplayBitmap(this SdrImage image)
    {
        var handle = System.Runtime.InteropServices.GCHandle.Alloc(image.Pixels, System.Runtime.InteropServices.GCHandleType.Pinned);
        try
        {
            return new Bitmap(PixelFormat.Bgra8888, AlphaFormat.Premul, handle.AddrOfPinnedObject(),
                new PixelSize(image.Width, image.Height), new Vector(96, 96), image.Stride);
        }
        finally
        {
            handle.Free();
        }
    }
}
