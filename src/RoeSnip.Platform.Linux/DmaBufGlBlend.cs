using System.Runtime.InteropServices;
using RoeSnip.Core.Capture;
using RoeSnip.Core.Color;

namespace RoeSnip.Platform.Linux;

/// <summary>Recording motion blend on the GPU (<see cref="RoeSnip.Core.Recording.MotionBlendClock"/>
/// says when and how much): the region of each source frame is kept in a small texture, added to a
/// half-float sum in linear light, and only the finished output frame is read back.</summary>
internal sealed unsafe partial class DmaBufGl
{
    private const string BlendHead = "#version 300 es\nprecision highp float;uniform highp sampler2D src;out vec4 o;\n";
    private const string AddFragment = BlendHead + "uniform float weight;" +
        "float dec(float e){return e<=0.04045?e/12.92:pow((e+0.055)/1.055,2.4);}\n" +
        "void main(){vec3 c=texelFetch(src,ivec2(gl_FragCoord.xy),0).rgb;" +
        "o=vec4(vec3(dec(c.r),dec(c.g),dec(c.b))*weight,weight);}";
    private const string ResolveFragment = BlendHead + "uniform int swap;" +
        "float enc(float l){return l<=0.0031308?l*12.92:1.055*pow(l,1.0/2.4)-0.055;}\n" +
        "void main(){vec4 a=texelFetch(src,ivec2(gl_FragCoord.xy),0);vec3 l=clamp(a.rgb/max(a.a,1e-6),0.0,1.0);" +
        "vec3 c=vec3(enc(l.r),enc(l.g),enc(l.b));o=vec4(swap==1?c.bgr:c,1.0);}";

    private uint _addProgram, _resolveProgram;

    /// <summary>The textures of one take's blend. All use on the GL thread through <see cref="DmaBufGl"/>.</summary>
    public sealed class Blend
    {
        internal uint HeldTex, HeldFbo, NextTex, NextFbo, SumTex, SumFbo, OutTex, OutFbo;
        internal bool SumStarted, Swap;
        public int Width { get; internal set; }
        public int Height { get; internal set; }
    }

    /// <summary>Null with <paramref name="why"/> when the driver cannot blend into a half-float target.</summary>
    public Blend? CreateBlend(int width, int height, out string why)
    {
        Blend? made = null;
        string error = "";
        Invoke(() =>
        {
            if (_addProgram == 0 && LinkProgram(AddFragment, out _addProgram) is { } e1) { error = "add " + e1; return; }
            if (_resolveProgram == 0 && LinkProgram(ResolveFragment, out _resolveProgram) is { } e2) { error = "resolve " + e2; return; }
            var b = new Blend { Width = width, Height = height };
            bool ok = BlendTexture(width, height, false, out b.HeldTex, out b.HeldFbo);
            ok &= BlendTexture(width, height, false, out b.NextTex, out b.NextFbo);
            ok &= BlendTexture(width, height, true, out b.SumTex, out b.SumFbo);
            ok &= BlendTexture(width, height, false, out b.OutTex, out b.OutFbo);
            int err = glGetError();
            if (ok && err == 0) { made = b; return; }
            error = $"blend framebuffer not usable (GL error 0x{err:X})";
            DeleteBlend(b);
        });
        why = error;
        return made;
    }

    private static bool BlendTexture(int width, int height, bool half, out uint texture, out uint fbo)
    {
        uint t, f;
        glGenTextures(1, &t);
        glBindTexture(Texture2D, t);
        glTexParameteri(Texture2D, TextureMinFilter, Nearest);
        glTexParameteri(Texture2D, TextureMagFilter, Nearest);
        if (half) glTexImage2D(Texture2D, 0, Rgba16F, width, height, 0, Rgba, HalfFloat, IntPtr.Zero);
        else glTexImage2D(Texture2D, 0, Rgba8, width, height, 0, Rgba, UnsignedByte, IntPtr.Zero);
        glGenFramebuffers(1, &f);
        glBindFramebuffer(Framebuffer, f);
        glFramebufferTexture2D(Framebuffer, ColorAttachment0, Texture2D, t, 0);
        texture = t;
        fbo = f;
        return glCheckFramebufferStatus(Framebuffer) == FramebufferComplete;
    }

    /// <summary>Takes the region at (x, y) of the newest frame as the arriving one (an HDR target is
    /// tone mapped first). Null on success, else the reason.</summary>
    public string? BlendLoad(Blend b, Target t, int x, int y, bool eightBit, ToneMapOptions opts, MonitorInfo monitor)
    {
        string? error = null;
        Invoke(() =>
        {
            uint source = t.Fbo;
            int sx = x, sy = y;
            if (!eightBit)
            {
                error = ToneRenderOnThread(t, x, y, b.Width, b.Height, opts, monitor);
                if (error is not null) return;
                source = t.ToneFbo;
                sx = sy = 0;
            }
            b.Swap = eightBit; // the tone pass already writes B,G,R
            glBindFramebuffer(0x8CA8, source);    // GL_READ_FRAMEBUFFER
            glBindFramebuffer(0x8CA9, b.NextFbo); // GL_DRAW_FRAMEBUFFER
            glBlitFramebuffer(sx, sy, sx + b.Width, sy + b.Height, 0, 0, b.Width, b.Height, 0x4000, Nearest);
            t.ReadPresentedNs = t.PresentedNs;
            int err = glGetError();
            if (err != 0) error = $"GL error 0x{err:X} keeping the frame";
        });
        return error;
    }

    /// <summary>The arriving frame becomes the held one.</summary>
    public void BlendSwap(Blend b) => Invoke(() =>
    {
        (b.HeldTex, b.NextTex) = (b.NextTex, b.HeldTex);
        (b.HeldFbo, b.NextFbo) = (b.NextFbo, b.HeldFbo);
    });

    /// <summary>Adds the held and the arriving frame to the open sum.</summary>
    public void BlendAdd(Blend b, float held, float next) => Invoke(() =>
    {
        if (held > 0) AddOnThread(b, b.HeldTex, held);
        if (next > 0) AddOnThread(b, b.NextTex, next);
    });

    private void AddOnThread(Blend b, uint texture, float weight)
    {
        if (b.SumStarted)
        {
            glEnable(0x0BE2); // GL_BLEND
            glBlendFunc(1, 1);
        }
        glBindFramebuffer(Framebuffer, b.SumFbo);
        glViewport(0, 0, b.Width, b.Height);
        glUseProgram(_addProgram);
        glActiveTexture(0x84C0);
        glBindTexture(Texture2D, texture);
        glUniform1i(glGetUniformLocation(_addProgram, "src"), 0);
        glUniform1f(glGetUniformLocation(_addProgram, "weight"), weight);
        glDrawArrays(Triangles, 0, 3);
        if (b.SumStarted) glDisable(0x0BE2);
        b.SumStarted = true;
    }

    /// <summary>Closes the sum; <paramref name="dest"/> (null = drop it) gets tight B,G,R,A bytes.</summary>
    public string? BlendFinish(Blend b, byte[]? dest)
    {
        string? error = null;
        Invoke(() =>
        {
            bool any = b.SumStarted;
            b.SumStarted = false;
            if (dest is null) return;
            if (!any || dest.Length < b.Width * b.Height * 4) { error = "nothing to write"; return; }
            glBindFramebuffer(Framebuffer, b.OutFbo);
            glViewport(0, 0, b.Width, b.Height);
            glUseProgram(_resolveProgram);
            glActiveTexture(0x84C0);
            glBindTexture(Texture2D, b.SumTex);
            glUniform1i(glGetUniformLocation(_resolveProgram, "src"), 0);
            glUniform1i(glGetUniformLocation(_resolveProgram, "swap"), b.Swap ? 1 : 0);
            glDrawArrays(Triangles, 0, 3);
            glPixelStorei(0x0D05, 1); // GL_PACK_ALIGNMENT
            fixed (byte* d = dest) glReadPixels(0, 0, b.Width, b.Height, Rgba, UnsignedByte, (IntPtr)d);
            int err = glGetError();
            if (err != 0) error = $"GL error 0x{err:X} in the motion blend";
        });
        return error;
    }

    public void DestroyBlend(Blend b)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        try { Invoke(() => DeleteBlend(b)); }
        catch { /* context gone */ }
    }

    private static void DeleteBlend(Blend b)
    {
        uint* textures = stackalloc uint[] { b.HeldTex, b.NextTex, b.SumTex, b.OutTex };
        uint* fbos = stackalloc uint[] { b.HeldFbo, b.NextFbo, b.SumFbo, b.OutFbo };
        glDeleteFramebuffers(4, fbos);
        glDeleteTextures(4, textures);
    }

    [DllImport(GlLib)] private static extern void glEnable(int cap);
    [DllImport(GlLib)] private static extern void glDisable(int cap);
    [DllImport(GlLib)] private static extern void glBlendFunc(int src, int dst);
}
