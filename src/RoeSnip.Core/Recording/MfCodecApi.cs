using System.Runtime.InteropServices;

namespace RoeSnip.Core.Recording;

/// <summary>Media Foundation's ICodecAPI on the H.264 encoder an IMFSinkWriter created, by raw
/// COM vtable calls (Vortice ships no ICodecAPI). Windows only at run time; Core compiles it on
/// every OS because both Windows apps share it. Call between SetInputMediaType and BeginWriting.</summary>
public static unsafe class MfCodecApi
{
    private static readonly Guid IidSinkWriterEx = new("588d72ab-5bc1-496a-8714-b70617141b25");
    private static readonly Guid IidCodecApi = new("901db4c7-31ce-41a2-85dc-8fa0bf41b8da");
    private static readonly Guid VideoEncoderCategory = new("f79eac7d-e545-4387-bdee-d647d7bde42a");
    private static readonly Guid RateControlModeKey = new("1c0608e9-370c-4710-8a58-cb6181c42423");
    private static readonly Guid CommonQualityKey = new("fcbf57a3-7ea5-4b0c-9644-69b40c39c391");

    private const uint RateControlQuality = 3; // eAVEncCommonRateControlMode_Quality
    private const ushort VtUi4 = 19;
    private const int SlotRelease = 2;
    private const int SlotCodecApiSetValue = 9;
    private const int SlotSinkWriterExGetTransformForStream = 14; // IUnknown 3 + IMFSinkWriter 11

    [StructLayout(LayoutKind.Explicit, Size = 16)]
    private struct Variant
    {
        [FieldOffset(0)] public ushort Vt;
        [FieldOffset(8)] public uint U4;
    }

    /// <summary>Switches the video encoder of <paramref name="streamIndex"/> to constant quality
    /// (0..100, higher is better). Returns null on success, else why it failed.</summary>
    public static string? SetConstantQuality(IntPtr sinkWriter, int streamIndex, int quality0To100)
    {
        if (sinkWriter == IntPtr.Zero) return "no sink writer";
        IntPtr ex = IntPtr.Zero;
        try
        {
            int hr = QueryInterface(sinkWriter, IidSinkWriterEx, out ex);
            if (hr < 0) return $"IMFSinkWriterEx unavailable (0x{hr:X8})";
            for (uint index = 0; index < 16; index++)
            {
                Guid category;
                IntPtr transform;
                hr = ((delegate* unmanaged[Stdcall]<IntPtr, uint, uint, Guid*, IntPtr*, int>)Slot(ex, SlotSinkWriterExGetTransformForStream))(
                    ex, (uint)streamIndex, index, &category, &transform);
                if (hr < 0) return "no H.264 encoder transform on the stream";
                try
                {
                    if (category != VideoEncoderCategory) continue;
                    hr = QueryInterface(transform, IidCodecApi, out IntPtr codec);
                    if (hr < 0) return $"ICodecAPI unavailable (0x{hr:X8})";
                    try
                    {
                        return SetU4(codec, RateControlModeKey, RateControlQuality, "rate control mode")
                            ?? SetU4(codec, CommonQualityKey, (uint)Math.Clamp(quality0To100, 0, 100), "quality");
                    }
                    finally
                    {
                        Release(codec);
                    }
                }
                finally
                {
                    Release(transform);
                }
            }
            return "no H.264 encoder transform on the stream";
        }
        finally
        {
            if (ex != IntPtr.Zero) Release(ex);
        }
    }

    private static string? SetU4(IntPtr codec, Guid api, uint value, string what)
    {
        var v = new Variant { Vt = VtUi4, U4 = value };
        int hr = ((delegate* unmanaged[Stdcall]<IntPtr, Guid*, Variant*, int>)Slot(codec, SlotCodecApiSetValue))(codec, &api, &v);
        return hr < 0 ? $"{what} refused (0x{hr:X8})" : null;
    }

    private static IntPtr Slot(IntPtr com, int index) => (*(IntPtr**)com)[index];

    private static int QueryInterface(IntPtr com, Guid iid, out IntPtr result)
    {
        IntPtr r;
        int hr = ((delegate* unmanaged[Stdcall]<IntPtr, Guid*, IntPtr*, int>)Slot(com, 0))(com, &iid, &r);
        result = hr < 0 ? IntPtr.Zero : r;
        return hr;
    }

    private static void Release(IntPtr com)
        => ((delegate* unmanaged[Stdcall]<IntPtr, uint>)Slot(com, SlotRelease))(com);
}
