using System;
using RoeSnip.Core.Capture;

namespace RoeSnip.Core.Recording;

/// <summary>One stream frame as the recorder's schedule needs it: its presentation time and whether
/// it changed the watched region.</summary>
public readonly record struct FrameNote(long PresentedNs, RegionChange Change);

/// <summary>Per-frame notes a screencast consumer writes for EVERY video buffer it dequeues (also
/// those it never imports or reads), so the recording pump sees the stream's and the region's
/// cadence even when it looks less often than frames arrive. Written on the PipeWire thread, drained
/// by the pump; keeps the newest 64. Idle (no work per frame) until <see cref="Watch"/>.</summary>
public sealed class FrameNoteLog
{
    private const int Capacity = 64;
    private readonly FrameNote[] _ring = new FrameNote[Capacity];
    private readonly object _gate = new();
    private int _head;
    private int _count;
    private int _left, _top, _width, _height, _monitorWidth, _monitorHeight;
    private volatile bool _watching;

    public bool Watching => _watching;

    /// <summary>Starts (or moves) the watched region, in monitor pixels; clears older notes.</summary>
    public void Watch(int left, int top, int width, int height, int monitorWidth, int monitorHeight)
    {
        lock (_gate)
        {
            _left = left;
            _top = top;
            _width = width;
            _height = height;
            _monitorWidth = monitorWidth;
            _monitorHeight = monitorHeight;
            _head = 0;
            _count = 0;
            _watching = width > 0 && height > 0;
        }
    }

    public void Stop()
    {
        lock (_gate)
        {
            _watching = false;
            _count = 0;
        }
    }

    /// <summary>A video buffer presented at <paramref name="presentedNs"/>. <paramref name="damage"/>
    /// is its SPA_META_VideoDamage region array in buffer pixels (<paramref name="hasDamage"/> false:
    /// the buffer carries no damage meta, the change is unknown).</summary>
    public void Add(long presentedNs, ReadOnlySpan<byte> damage, bool hasDamage, int bufferWidth, int bufferHeight)
    {
        if (!_watching || presentedNs <= 0) return;
        lock (_gate)
        {
            if (!_watching) return;
            var change = RegionChange.Unknown;
            if (hasDamage)
            {
                double sx = bufferWidth > 0 && _monitorWidth > 0 ? (double)_monitorWidth / bufferWidth : 1.0;
                double sy = bufferHeight > 0 && _monitorHeight > 0 ? (double)_monitorHeight / bufferHeight : 1.0;
                change = SpaDamageMeta.Classify(damage, _left, _top, _width, _height, sx, sy);
            }
            _ring[(_head + _count) % Capacity] = new FrameNote(presentedNs, change);
            if (_count < Capacity) _count++;
            else _head = (_head + 1) % Capacity;
        }
    }

    /// <summary>Moves the oldest notes into <paramref name="into"/>; returns how many.</summary>
    public int Drain(Span<FrameNote> into)
    {
        lock (_gate)
        {
            int n = Math.Min(_count, into.Length);
            for (int i = 0; i < n; i++) into[i] = _ring[(_head + i) % Capacity];
            _head = (_head + n) % Capacity;
            _count -= n;
            return n;
        }
    }
}
