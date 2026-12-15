using RoeSnip.Core.Capture;
using RoeSnip.Core.Color;

namespace RoeSnip.Core.Recording;

/// <summary>Draws a cursor sprite (premultiplied sRGB BGRA) into a captured frame, clipped to the
/// frame, alpha kept opaque. Used where the capture source delivers frames without a pointer
/// (Wayland screencast metadata, X11 XFixes, macOS GIF takes).</summary>
public static class CursorCompositor
{
    /// <summary>Tight BGRA8 frame. <paramref name="pointerX"/>/<paramref name="pointerY"/> are the
    /// pointer hotspot in frame px; the sprite's top-left goes at pointer minus hotspot. Returns false
    /// when nothing of the sprite falls inside the frame.</summary>
    public static bool Draw(byte[] frame, int frameWidth, int frameHeight, CursorSprite sprite, int pointerX, int pointerY)
        => Draw(frame, FrameFormat.Bgra8Srgb, frameWidth, frameHeight, frameWidth * 4, 1.0, sprite, pointerX, pointerY);

    /// <summary>Any frame layout: BGRA8 sRGB, or FP16 linear RGBA where 1.0 *
    /// <paramref name="sdrWhiteInBufferUnits"/> is SDR white (the sprite is drawn at SDR white, as
    /// the OS draws it).</summary>
    public static bool Draw(byte[] pixels, FrameFormat format, int width, int height, int stride,
        double sdrWhiteInBufferUnits, CursorSprite sprite, int pointerX, int pointerY)
    {
        int left = pointerX - sprite.HotspotX, top = pointerY - sprite.HotspotY;
        int x0 = Math.Max(0, left), y0 = Math.Max(0, top);
        int x1 = Math.Min(width, left + sprite.Width), y1 = Math.Min(height, top + sprite.Height);
        if (x0 >= x1 || y0 >= y1) return false;
        var src = sprite.Bgra;
        bool fp16 = format == FrameFormat.Fp16ScRgb;
        float white = (float)sdrWhiteInBufferUnits;
        for (int y = y0; y < y1; y++)
        {
            int s = ((y - top) * sprite.Width + (x0 - left)) * 4;
            int d = y * stride + x0 * (fp16 ? 8 : 4);
            for (int x = x0; x < x1; x++, s += 4, d += fp16 ? 8 : 4)
            {
                int a = src[s + 3];
                if (a == 0) continue;
                if (fp16)
                {
                    BlendFp16(pixels, d, src[s + 2], a, white);
                    BlendFp16(pixels, d + 2, src[s + 1], a, white);
                    BlendFp16(pixels, d + 4, src[s], a, white);
                    BitConverter.TryWriteBytes(pixels.AsSpan(d + 6, 2), (Half)1.0f);
                    continue;
                }
                if (a == 255)
                {
                    pixels[d] = src[s];
                    pixels[d + 1] = src[s + 1];
                    pixels[d + 2] = src[s + 2];
                }
                else
                {
                    int inv = 255 - a;
                    pixels[d] = (byte)Math.Min(255, src[s] + (pixels[d] * inv + 127) / 255);
                    pixels[d + 1] = (byte)Math.Min(255, src[s + 1] + (pixels[d + 1] * inv + 127) / 255);
                    pixels[d + 2] = (byte)Math.Min(255, src[s + 2] + (pixels[d + 2] * inv + 127) / 255);
                }
                pixels[d + 3] = 255;
            }
        }
        return true;
    }

    /// <summary>One FP16 channel: the premultiplied sRGB byte un-premultiplied, decoded to linear at
    /// SDR white and blended over the frame's linear value.</summary>
    private static void BlendFp16(byte[] pixels, int offset, byte premultiplied, int alpha, float white)
    {
        float a = alpha / 255f;
        byte straight = (byte)Math.Min(255, (premultiplied * 255 + alpha / 2) / alpha);
        float sprite = ColorMath.SrgbByteToLinear(straight) * white * a;
        float under = (float)BitConverter.ToHalf(pixels, offset);
        BitConverter.TryWriteBytes(pixels.AsSpan(offset, 2), (Half)(sprite + under * (1f - a)));
    }
}
