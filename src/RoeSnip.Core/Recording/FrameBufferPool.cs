using System;
using System.Collections.Concurrent;
using System.Threading;

namespace RoeSnip.Core.Recording;

/// <summary>Reusable same-size frame arrays for a recording source (a 2558x1432 BGRA frame is 14.6 MB,
/// LOH). A buffer is returned only when its CapturedFrame is disposed, so it is never rewritten while
/// the channel, the encoder loop or its raw baseline still holds the frame. A frame that is never
/// disposed just leaves the pool to allocate; stale content is overwritten by the next full copy.</summary>
public sealed class FrameBufferPool
{
    private readonly int _size;
    private readonly int _max;
    private readonly ConcurrentBag<byte[]> _free = new();
    private int _count;

    public FrameBufferPool(int size, int maxPooled = 8)
    {
        _size = size;
        _max = maxPooled;
    }

    public byte[] Rent() => _free.TryTake(out var buffer) ? Take(buffer) : new byte[_size];

    private byte[] Take(byte[] buffer)
    {
        Interlocked.Decrement(ref _count);
        return buffer;
    }

    public void Return(byte[] buffer)
    {
        if (buffer.Length != _size) return;
        if (Interlocked.Increment(ref _count) > _max)
        {
            Interlocked.Decrement(ref _count);
            return;
        }
        _free.Add(buffer);
    }
}
