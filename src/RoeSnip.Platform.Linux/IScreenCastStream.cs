using RoeSnip.Core.Capture;

namespace RoeSnip.Platform.Linux;

/// <summary>A kept-open screencast stream holding the newest frame of one monitor: the 8-bit GStreamer
/// pipeline (<see cref="ScreenCastStream"/>) or, on an HDR monitor, the half-float DMA-BUF consumer
/// (<see cref="HdrScreenCastStream"/>).</summary>
internal interface IScreenCastStream : IDisposable
{
    ScreenCastStreamGeometry Geometry { get; }
    string? DeadReason { get; }
    bool IsDead { get; }

    /// <summary>Bumped for every new frame; lets the recorder skip unchanged frames.</summary>
    long Sequence { get; }

    /// <summary>Per-frame pts and region damage for the recorder (every buffer, also those never
    /// read); null when the consumer sees no buffer metadata (the gst pipeline).</summary>
    RoeSnip.Core.Recording.FrameNoteLog? Notes { get; }

    /// <summary>CLOCK_MONOTONIC ns the newest frame was presented at (mutter's Header meta pts, else
    /// its arrival); 0 before the first frame.</summary>
    long PresentedNs { get; }

    bool WaitForFirstSample(TimeSpan timeout);

    /// <summary>Starts or stops the compositor producing frames for this stream. An idle stream keeps
    /// its newest frame, which goes stale when the screen changes: wake it and wait with
    /// <see cref="WaitForFrameAfter"/> before reading.</summary>
    void SetActive(bool active);

    /// <summary>Waits for a frame newer than <paramref name="sequence"/>. False on timeout or when the stream died.</summary>
    bool WaitForFrameAfter(long sequence, TimeSpan timeout);

    /// <summary>Copies a block of the newest frame as tight BGRA8 (see <see cref="ScreenCastStream.TryCopy"/>).
    /// <paramref name="presentedNs"/> is the copied content's own <see cref="PresentedNs"/> (0 = unknown).</summary>
    bool TryCopy(int srcLeft, int srcTop, int outWidth, int outHeight,
        int monitorWidth, int monitorHeight, byte[] dest, out long sequence, out long presentedNs, out string? sizeNote);

    /// <summary>The recording copy: like <see cref="TryCopy"/>, but an HDR stream tone-maps with the
    /// take's fixed <paramref name="toneMap"/> (on the GPU when it can). SDR streams ignore it.</summary>
    bool TryCopyRecording(int srcLeft, int srcTop, int outWidth, int outHeight,
        int monitorWidth, int monitorHeight, RoeSnip.Core.Color.ToneMapOptions toneMap, byte[] dest,
        out long sequence, out long presentedNs, out string? sizeNote)
        => TryCopy(srcLeft, srcTop, outWidth, outHeight, monitorWidth, monitorHeight, dest,
            out sequence, out presentedNs, out sizeNote);

    /// <summary>A GPU motion blend of a region of this stream, or null when it cannot (the frames are
    /// not on the GPU, or the buffer is not the monitor's size): the recorder then picks whole frames.</summary>
    IRegionBlend? CreateBlend(int width, int height, int monitorWidth, int monitorHeight,
        RoeSnip.Core.Color.ToneMapOptions toneMap) => null;
}

/// <summary>The pixels of a recording motion blend; <see cref="RoeSnip.Core.Recording.MotionBlendClock"/>
/// says when to call what. A false return means the GPU refused: stop blending for this take.</summary>
internal interface IRegionBlend : IDisposable
{
    /// <summary>Takes the region of the newest frame as the arriving one.</summary>
    bool Load(int left, int top, out long sequence, out long presentedNs);
    void Add(float held, float next);
    /// <summary>The arriving frame becomes the held one.</summary>
    void Swap();
    /// <summary>Closes the output frame into <paramref name="dest"/> as tight BGRA, or drops it (null).</summary>
    bool Finish(byte[]? dest);
}
