using System;
using System.Runtime.InteropServices;
using System.Text;
using RoeSnip.Core.Diagnostics;
using RoeSnip.Core.Recording;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace RoeSnip.Platform.Windows;

/// <summary>Motion blend of a WGC recording (<see cref="MotionBlendClock"/> says when and how much):
/// a source faster than the take has every frame blended on the GPU, in linear light, into the output
/// frames it was shown in, so only finished frames are read back. Compiled into both apps (the WPF
/// project links this file). The owner serialises every call with the lock of its device context.</summary>
internal sealed unsafe class RegionMotionBlend : IDisposable
{
    private readonly ID3D11Device _device;
    private readonly int _width;
    private readonly int _height;
    private readonly int _targetFps;
    private MotionBlendClock _clock;
    private readonly Action<ID3D11Texture2D, long> _store;
    private Textures? _textures;
    private bool _failed;

    /// <param name="store">Takes a finished frame (region-sized, the source's format) with its stamp;
    /// the texture is reused, so it copies it at once.</param>
    public RegionMotionBlend(ID3D11Device device, int width, int height, int targetFps, Action<ID3D11Texture2D, long> store)
    {
        _device = device;
        _width = width;
        _height = height;
        _targetFps = targetFps;
        _clock = new MotionBlendClock(targetFps, System.Diagnostics.Stopwatch.Frequency);
        _store = store;
    }

    /// <summary>The take is a GIF: whole-centisecond frame times. Before the first frame.</summary>
    public void SetGif()
        => _clock = new MotionBlendClock(_targetFps, System.Diagnostics.Stopwatch.Frequency, System.Diagnostics.Stopwatch.Frequency / 100);

    public bool Running => _clock.Running;

    public string Summary => _clock.Summary(0);

    /// <summary>A source frame was presented. True when it was blended: the caller is done with it.
    /// False = pick or drop it as usual.</summary>
    public bool Frame(ID3D11Texture2D source, Box region, long presented, long now, ref PresentedFrameSchedule schedule)
    {
        _clock.Observe(presented);
        if (_failed || !schedule.Started || !_clock.Active(now))
        {
            Finish(now, ref schedule);
            return false;
        }
        try
        {
            var context = _device.ImmediateContext;
            _textures ??= new Textures(_device, _width, _height, source.Description.Format);
            context.CopySubresourceRegion(_textures.Next, 0, 0, 0, 0, source, 0, region);
            long shown = presented + schedule.Offset;
            if (_clock.Running)
            {
                _clock.Arrive(shown);
                StepTo(shown, ref schedule);
                _clock.Arrived();
            }
            else
            {
                _clock.Begin(shown, schedule.LastStamp, schedule.Origin);
            }
            _textures.Swap();
            return true;
        }
        catch (Exception ex) when (ex is SharpGen.Runtime.SharpGenException or InvalidOperationException or DllNotFoundException)
        {
            Fail(ex);
            return false;
        }
    }

    /// <summary>Called on a timer while <see cref="Running"/>: WGC sends nothing once the screen stops
    /// changing, and the last picture must still be written.</summary>
    public void Tick(long now, ref PresentedFrameSchedule schedule)
    {
        if (!_clock.Running) return;
        if (!_clock.Active(now))
        {
            Finish(now, ref schedule);
            return;
        }
        try { StepTo(now + schedule.Offset - _clock.Lag, ref schedule); }
        catch (SharpGen.Runtime.SharpGenException ex) { Fail(ex); }
    }

    /// <summary>Writes everything up to now and stops blending (slower again, paused, or the end).</summary>
    public void Finish(long now, ref PresentedFrameSchedule schedule)
    {
        if (!_clock.Running) return;
        try { StepTo(now + schedule.Offset, ref schedule); }
        catch (SharpGen.Runtime.SharpGenException ex) { Fail(ex); }
        _clock.End();
        if (_textures is not null) _textures.SumStarted = false;
    }

    private void Fail(Exception ex)
    {
        _failed = true;
        _clock.End();
        FileLog.Write($"RoeSnip: motion blend unavailable ({ex.Message}); recording whole frames only");
    }

    private void StepTo(long until, ref PresentedFrameSchedule schedule)
    {
        while (_clock.Step(until, out var step))
        {
            _textures!.Add(_device.ImmediateContext, step.Held, step.Next);
            if (!step.End) continue;
            if (step.Emit)
            {
                schedule.NoteBlended(step.Stamp);
                _store(_textures.Resolve(_device.ImmediateContext), step.Stamp);
            }
            _textures.SumStarted = false;
        }
    }

    public void Dispose() => _textures?.Dispose();

    /// <summary>The held and the arriving frame, their weighted sum and the finished frame.</summary>
    private sealed class Textures : IDisposable
    {
        private const string Shader = @"
cbuffer Params : register(b0) { float held; float next; float gamma; float unused; };
Texture2D<float4> a : register(t0);
Texture2D<float4> b : register(t1);
float4 vs(uint id : SV_VertexID) : SV_Position { float2 p = float2((id << 1) & 2, id & 2); return float4(p * float2(2, -2) + float2(-1, 1), 0, 1); }
float3 dec(float3 e) { return gamma > 0.5 ? (e <= 0.04045 ? e / 12.92 : pow(abs((e + 0.055) / 1.055), 2.4)) : e; }
float3 enc(float3 l) { l = saturate(l); return l <= 0.0031308 ? l * 12.92 : 1.055 * pow(abs(l), 1.0 / 2.4) - 0.055; }
float4 add(float4 pos : SV_Position) : SV_Target {
  int3 p = int3(pos.xy, 0);
  return float4(dec(a.Load(p).rgb) * held + dec(b.Load(p).rgb) * next, held + next);
}
float4 resolve(float4 pos : SV_Position) : SV_Target {
  float4 s = a.Load(int3(pos.xy, 0));
  float3 l = s.rgb / max(s.a, 1e-6);
  return float4(gamma > 0.5 ? enc(l) : l, 1);
}";

        private readonly int _width, _height;
        private readonly float _gamma;
        private readonly ID3D11Texture2D _sum, _out;
        private readonly ID3D11RenderTargetView _sumTarget, _outTarget;
        private readonly ID3D11ShaderResourceView _sumView;
        private readonly ID3D11VertexShader _vs;
        private readonly ID3D11PixelShader _add, _resolve;
        private readonly ID3D11Buffer _params;
        private readonly ID3D11BlendState _additive;
        private ID3D11Texture2D _held;
        private ID3D11ShaderResourceView _heldView, _nextView;
        public ID3D11Texture2D Next { get; private set; }
        public bool SumStarted;

        public Textures(ID3D11Device device, int width, int height, Format format)
        {
            _width = width;
            _height = height;
            _gamma = format == Format.R16G16B16A16_Float ? 0f : 1f; // scRGB is linear already
            _vs = device.CreateVertexShader(Compile("vs", "vs_4_0"));
            _add = device.CreatePixelShader(Compile("add", "ps_4_0"));
            _resolve = device.CreatePixelShader(Compile("resolve", "ps_4_0"));
            ID3D11Texture2D Make(Format f, BindFlags bind) => device.CreateTexture2D(new Texture2DDescription
            {
                Width = (uint)width, Height = (uint)height, MipLevels = 1, ArraySize = 1, Format = f,
                SampleDescription = new SampleDescription(1, 0), Usage = ResourceUsage.Default, BindFlags = bind,
            });
            _held = Make(format, BindFlags.ShaderResource);
            Next = Make(format, BindFlags.ShaderResource);
            _sum = Make(Format.R16G16B16A16_Float, BindFlags.ShaderResource | BindFlags.RenderTarget);
            _out = Make(format, BindFlags.RenderTarget);
            _heldView = device.CreateShaderResourceView(_held);
            _nextView = device.CreateShaderResourceView(Next);
            _sumView = device.CreateShaderResourceView(_sum);
            _sumTarget = device.CreateRenderTargetView(_sum);
            _outTarget = device.CreateRenderTargetView(_out);
            _params = device.CreateBuffer(new BufferDescription(16, BindFlags.ConstantBuffer));
            var blend = new BlendDescription(Blend.One, Blend.One);
            _additive = device.CreateBlendState(blend);
        }

        public void Swap()
        {
            (_held, Next) = (Next, _held);
            (_heldView, _nextView) = (_nextView, _heldView);
        }

        public void Add(ID3D11DeviceContext context, float held, float next)
        {
            Draw(context, _add, _sumTarget, _heldView, _nextView, held, next, SumStarted ? _additive : null);
            SumStarted = true;
        }

        public ID3D11Texture2D Resolve(ID3D11DeviceContext context)
        {
            Draw(context, _resolve, _outTarget, _sumView, null, 0, 0, null);
            return _out;
        }

        private void Draw(ID3D11DeviceContext context, ID3D11PixelShader shader, ID3D11RenderTargetView target,
            ID3D11ShaderResourceView a, ID3D11ShaderResourceView? b, float held, float next, ID3D11BlendState? blend)
        {
            float* p = stackalloc float[] { held, next, _gamma, 0 };
            context.UpdateSubresource(_params, 0, null, (IntPtr)p, 0, 0);
            context.IASetInputLayout(null);
            context.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
            context.VSSetShader(_vs);
            context.PSSetShader(shader);
            context.PSSetConstantBuffer(0, _params);
            context.PSSetShaderResource(0, a);
            context.PSSetShaderResource(1, b!);
            context.RSSetViewport(new Viewport(0, 0, _width, _height, 0, 1));
            context.OMSetBlendState(blend);
            context.OMSetRenderTargets(target);
            context.Draw(3, 0);
            // Unbound again: the sum is read right after it was drawn to, and the held pair is copied into.
            context.OMSetRenderTargets((ID3D11RenderTargetView)null!);
            context.PSSetShaderResource(0, null!);
            context.PSSetShaderResource(1, null!);
        }

        public void Dispose()
        {
            foreach (IDisposable d in new IDisposable[] { _heldView, _nextView, _sumView, _sumTarget, _outTarget,
                _held, Next, _sum, _out, _vs, _add, _resolve, _params, _additive })
            {
                d.Dispose();
            }
        }

        private static byte[] Compile(string entry, string target)
        {
            byte[] source = Encoding.ASCII.GetBytes(Shader);
            int hr = D3DCompile(source, (nuint)source.Length, null, IntPtr.Zero, IntPtr.Zero, entry, target, 1u << 15 /* O3 */, 0,
                out IntPtr code, out IntPtr errors);
            string message = errors == IntPtr.Zero ? "" : Encoding.ASCII.GetString(Take(errors)).TrimEnd('\0', '\n');
            if (hr < 0 || code == IntPtr.Zero) throw new InvalidOperationException($"shader {entry}: 0x{hr:X8} {message}");
            return Take(code);
        }

        /// <summary>Copies an ID3DBlob (vtable: IUnknown, GetBufferPointer, GetBufferSize) and releases it.</summary>
        private static byte[] Take(IntPtr blob)
        {
            void** vtable = *(void***)blob;
            byte* data = ((delegate* unmanaged[Stdcall]<IntPtr, byte*>)vtable[3])(blob);
            nuint size = ((delegate* unmanaged[Stdcall]<IntPtr, nuint>)vtable[4])(blob);
            var bytes = new ReadOnlySpan<byte>(data, (int)size).ToArray();
            Marshal.Release(blob);
            return bytes;
        }

        [DllImport("d3dcompiler_47.dll", CharSet = CharSet.Ansi, BestFitMapping = false)]
        private static extern int D3DCompile(byte[] source, nuint size, string? name, IntPtr defines, IntPtr include,
            string entry, string target, uint flags1, uint flags2, out IntPtr code, out IntPtr errors);
    }
}
