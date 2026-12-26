using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using RoeSnip.Core.Capture;

namespace RoeSnip.Core.Recording.Gif;

/// <summary>Encodes GIF frames on several threads and writes them in order; the bytes are the same as
/// encoding them one by one. A full-screen busy frame costs 100-200 ms of one core (palette, dither,
/// LZW), so a single thread fell to 5 fps.
///
/// What frame N needs from the ones before it: the diff (<see cref="GifDelta.DiffRow"/>, done by the
/// caller before <see cref="Submit"/>; it compares source pixels only) and the previous palette, which is
/// kept or carried over when it still fits. So each worker does the palette work that does not need the
/// previous one first, waits for it, decides, publishes its own, and dithers and compresses in parallel
/// with the others. Workers take jobs in order, so the oldest one never waits for a job that has no worker.
///
/// Threads and job buffers are made as a backlog appears: a small or quiet recording uses one. Workers run
/// below normal priority so a game being recorded keeps the CPU.</summary>
internal sealed class GifFramePipeline : IDisposable
{
    private const int DisposalDoNotDispose = 0x04;
    private const long MaxBufferBytes = 1L << 30;

    private readonly Stream _stream;
    private readonly int _width;
    private readonly int _height;
    private readonly GifEncoderOptions _options;
    private readonly int _maxJobs;
    private readonly int _maxWorkers;
    private readonly bool _inline; // stage timings are per thread: measure on the caller's
    private readonly BlockingCollection<Job> _work = new();
    private readonly List<Thread> _workers = new();
    private readonly object _gate = new(); // everything below
    private readonly Stack<Job> _free = new();
    private readonly Queue<Job> _order = new();
    private int _jobs;
    private int _idle;
    private bool _writing;
    private Exception? _error;
    private Palette _lastPalette = Palette.None;

    public GifFramePipeline(Stream stream, int width, int height, GifEncoderOptions options)
    {
        _stream = stream;
        _width = width;
        _height = height;
        _options = options;
        _inline = GifEncoderStageTimings.Enabled;
        _maxWorkers = Math.Clamp(Environment.ProcessorCount - 2, 1, 24);
        // A job is about 10 bytes a pixel.
        _maxJobs = (int)Math.Clamp(MaxBufferBytes / Math.Max(1, width * (long)height * 10), 2, _maxWorkers + 2);
    }

    private sealed class Palette
    {
        public static readonly Palette None = new();
        public readonly byte[] Bgr = new byte[255 * 3];
        public int Count;
        public readonly ManualResetEventSlim Ready = new(false);

        static Palette() => None.Ready.Set();
    }

    /// <summary>One frame on its way to the file, with every buffer its encoding needs (reused).</summary>
    public sealed class Job
    {
        internal readonly byte[] Pixels;
        /// <summary>Marks from the diff, then palette indices.</summary>
        internal readonly byte[] Index;
        internal RectPhysical Box;
        internal bool Opaque; // paints the whole canvas
        internal readonly MemoryStream Head = new();
        internal readonly MemoryStream Data = new();
        internal byte[]? Painted;
        internal byte[]? BoxIndex;
        internal readonly GifOctreeQuantizer Quantizer = new();
        internal readonly GifNearestColorLut Lut = new();
        internal readonly GifLzwEncoder Lzw = new();
        internal GifPaletteSeeder? Seeder;
        internal GifDiffusionBuffers? Diffusion;
        internal readonly byte[] OwnPalette = new byte[255 * 3];
        internal bool ForceRebuild;
        internal ushort DelayCs;
        internal bool DelayKnown, Encoded;
        private readonly GifFramePipeline Owner;
        private Palette? _previous, _palette;

        internal Job(GifFramePipeline owner)
        {
            Owner = owner;
            int pixels = owner._width * owner._height;
            Pixels = new byte[pixels * 4];
            Index = new byte[pixels];
        }

        internal void Link(object previous, object palette)
        {
            _previous = (Palette)previous;
            _palette = (Palette)palette;
        }

        /// <summary>How long the frame shows; it is written once this and its bytes are there.</summary>
        internal void SetDelay(ushort centiseconds)
        {
            lock (Owner._gate)
            {
                DelayCs = centiseconds;
                DelayKnown = true;
            }
            Owner.WriteReady();
        }

        internal void Encode()
        {
            var o = Owner._options;
            var palette = _palette!;
            try
            {
                ReadOnlySpan<byte> painted = Pixels;
                if (!Opaque)
                {
                    long t = Now();
                    painted = Gather();
                    GifEncoderStageTimings.CollectPaintedTicks += Now() - t;
                }

                long paletteT0 = Now();
                var previous = _previous!;
                int own = -1;
                bool seedable = false;
                if (o.StablePalette)
                {
                    Seeder ??= new GifPaletteSeeder();
                    seedable = Seeder.Prepare(painted, o.MaxPaletteColors);
                }
                // Not worth waiting: it will most likely be needed.
                if (!seedable && !previous.Ready.IsSet) own = Quantizer.BuildPalette(painted, o.MaxPaletteColors, OwnPalette);
                previous.Ready.Wait();

                if (!ForceRebuild && previous.Count > 0 && GifOctreeQuantizer.MaxErrorAgainst(
                    painted, previous.Bgr, previous.Count, o.PaletteReuseErrorThreshold + 1) <= o.PaletteReuseErrorThreshold)
                {
                    Copy(previous.Bgr, previous.Count);
                }
                else
                {
                    int seeded = -1;
                    if (seedable && previous.Count > 1)
                    {
                        // Stable palette: carry the previous entries over (see GifPaletteSeeder). Tolerance
                        // floor of 6 because bucket means are never exact, so 0 could never be "covered".
                        Buffer.BlockCopy(previous.Bgr, 0, palette.Bgr, 0, palette.Bgr.Length);
                        seeded = Seeder!.Seed(palette.Bgr, previous.Count, o.MaxPaletteColors,
                            Math.Max((int)o.PaletteReuseErrorThreshold, 6));
                    }
                    if (seeded > 0)
                    {
                        palette.Count = seeded;
                    }
                    else
                    {
                        if (own < 0) own = Quantizer.BuildPalette(painted, o.MaxPaletteColors, OwnPalette);
                        Copy(OwnPalette, own);
                    }
                }
                palette.Ready.Set();
                _previous = null; // no chain of old palettes
                Lut.Rebuild(palette.Bgr, palette.Count);
                GifEncoderStageTimings.PaletteTicks += Now() - paletteT0;

                long classifyT0 = Now();
                int transparentIndex = palette.Count;
                if (o.UsesDiffusion) Diffusion ??= new GifDiffusionBuffers(Owner._width);
                GifDelta.Paint(Pixels, Index, Owner._width, Box, Lut, palette.Bgr, transparentIndex,
                    o.DitherErrorFloor, o.LossyRunThresholdSq, o.DitherMode, o.DitherStrength, Diffusion);
                GifEncoderStageTimings.ClassifyAndPaintTicks += Now() - classifyT0;

                long packT0 = Now();
                int boxWidth = Box.Width, boxHeight = Box.Height;
                if (BoxIndex is null || BoxIndex.Length < boxWidth * boxHeight) BoxIndex = new byte[boxWidth * boxHeight];
                for (int y = 0; y < boxHeight; y++)
                {
                    Array.Copy(Index, (Box.Top + y) * Owner._width + Box.Left, BoxIndex, y * boxWidth, boxWidth);
                }
                int physicalLctSize = NextPowerOfTwoAtLeastTwo(palette.Count + 1); // + the transparent slot
                WriteHead(palette, transparentIndex, physicalLctSize);
                GifEncoderStageTimings.PackAndHeaderTicks += Now() - packT0;

                long lzwT0 = Now();
                Data.SetLength(0);
                Lzw.Encode(Data, BoxIndex.AsSpan(0, boxWidth * boxHeight), Math.Max(2, Log2(physicalLctSize)));
                GifEncoderStageTimings.LzwTicks += Now() - lzwT0;
            }
            finally
            {
                palette.Ready.Set(); // a failed frame must not hang the ones after it
            }

            void Copy(byte[] from, int count)
            {
                Buffer.BlockCopy(from, 0, palette.Bgr, 0, count * 3);
                palette.Count = count;
            }
        }

        private static long Now() => GifEncoderStageTimings.Enabled ? Stopwatch.GetTimestamp() : 0;

        /// <summary>The marked pixels as dense B,G,R,A quads, row by row.</summary>
        private ReadOnlySpan<byte> Gather()
        {
            Painted ??= new byte[Pixels.Length];
            var from = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(Pixels);
            var to = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(Painted.AsSpan());
            int count = 0;
            for (int y = Box.Top; y < Box.Bottom; y++)
            {
                int row = y * Owner._width;
                for (int i = row + Box.Left, end = row + Box.Right; i < end; i++)
                {
                    if (Index[i] != 0) to[count++] = from[i];
                }
            }
            return Painted.AsSpan(0, count * 4);
        }

        private void WriteHead(Palette palette, int transparentIndex, int physicalLctSize)
        {
            var s = Head;
            s.SetLength(0);
            // ---- Graphic Control Extension; WriteReady fills in the delay ----
            s.WriteByte(0x21);
            s.WriteByte(0xF9);
            s.WriteByte(0x04);
            s.WriteByte((byte)(DisposalDoNotDispose | (Opaque ? 0x00 : 0x01)));
            s.WriteByte(0);
            s.WriteByte(0);
            s.WriteByte((byte)transparentIndex);
            s.WriteByte(0x00); // block terminator

            // ---- Image Descriptor ----
            s.WriteByte(0x2C);
            foreach (int v in new[] { Box.Left, Box.Top, Box.Width, Box.Height })
            {
                s.WriteByte((byte)(v & 0xFF));
                s.WriteByte((byte)(v >> 8));
            }
            s.WriteByte((byte)(0x80 | (Log2(physicalLctSize) - 1))); // LCT present, not interlaced/sorted

            // ---- Local Color Table: real colors, then zeros for the transparent slot and the padding
            // up to the power-of-two size. GIF89a stores Red, Green, Blue; every palette buffer here is
            // B,G,R like the app's pixels, so the swap happens at the one place bytes leave. ----
            for (int i = 0; i < palette.Count; i++)
            {
                s.WriteByte(palette.Bgr[i * 3 + 2]);
                s.WriteByte(palette.Bgr[i * 3 + 1]);
                s.WriteByte(palette.Bgr[i * 3]);
            }
            for (int i = (physicalLctSize - palette.Count) * 3; i > 0; i--) s.WriteByte(0);
        }
    }

    /// <summary>A job to fill; waits while every buffer is in use (the encoder cannot keep up).</summary>
    public Job Rent()
    {
        lock (_gate)
        {
            while (true)
            {
                Rethrow();
                if (_free.TryPop(out var job)) return job;
                if (_jobs < _maxJobs)
                {
                    _jobs++;
                    return new Job(this);
                }
                Monitor.Wait(_gate);
            }
        }
    }

    public void GiveBack(Job job)
    {
        lock (_gate)
        {
            _free.Push(job);
            Monitor.PulseAll(_gate);
        }
    }

    public void Submit(Job job, bool forceRebuild)
    {
        job.ForceRebuild = forceRebuild;
        var palette = new Palette();
        job.Link(_lastPalette, palette);
        _lastPalette = palette;
        bool spawn;
        lock (_gate)
        {
            _order.Enqueue(job);
            spawn = !_inline && _idle <= _work.Count && _workers.Count < _maxWorkers;
        }
        if (_inline)
        {
            Run(job);
            return;
        }
        if (spawn)
        {
            var worker = new Thread(Work) { IsBackground = true, Name = "RoeSnip-GifEncode", Priority = ThreadPriority.BelowNormal };
            _workers.Add(worker);
            worker.Start();
        }
        _work.Add(job);
    }

    private void Work()
    {
        while (true)
        {
            Interlocked.Increment(ref _idle);
            bool got = _work.TryTake(out var job, Timeout.Infinite);
            Interlocked.Decrement(ref _idle);
            if (!got) return;
            Run(job!);
        }
    }

    private void Run(Job job)
    {
        try
        {
            job.Encode();
        }
        catch (Exception ex)
        {
            Fail(ex);
        }
        lock (_gate) job.Encoded = true;
        WriteReady();
    }

    private void Fail(Exception ex)
    {
        lock (_gate)
        {
            _error ??= ex;
            Monitor.PulseAll(_gate);
        }
    }

    private void Rethrow()
    {
        if (_error is not null) throw new IOException("GIF encoding failed: " + _error.Message, _error);
    }

    /// <summary>Writes every finished frame at the head of the line (one thread at a time).</summary>
    private void WriteReady()
    {
        while (true)
        {
            Job job;
            lock (_gate)
            {
                if (_writing || _error is not null || !_order.TryPeek(out job!) || !job.Encoded || !job.DelayKnown) return;
                _writing = true;
            }
            try
            {
                byte[] head = job.Head.GetBuffer();
                head[4] = (byte)(job.DelayCs & 0xFF);
                head[5] = (byte)(job.DelayCs >> 8);
                _stream.Write(head, 0, (int)job.Head.Length);
                _stream.Write(job.Data.GetBuffer(), 0, (int)job.Data.Length);
            }
            catch (Exception ex)
            {
                Fail(ex);
            }
            lock (_gate)
            {
                _writing = false;
                _order.Dequeue();
                job.Encoded = job.DelayKnown = false;
                _free.Push(job);
                Monitor.PulseAll(_gate);
            }
        }
    }

    /// <summary>Waits until every submitted frame is in the file.</summary>
    public void Drain()
    {
        lock (_gate)
        {
            while (_order.Count > 0 && _error is null) Monitor.Wait(_gate);
            Rethrow();
        }
    }

    public void Dispose()
    {
        Fail(new ObjectDisposedException(nameof(GifEncoder))); // nothing more is written
        _work.CompleteAdding();
        foreach (var worker in _workers) worker.Join();
    }

    /// <summary>Smallest power of two, at least 2, that is &gt;= <paramref name="n"/> - the GIF color
    /// table's physical size is always a power of two from 2 to 256.</summary>
    private static int NextPowerOfTwoAtLeastTwo(int n)
    {
        int p = 2;
        while (p < n) p <<= 1;
        return p;
    }

    private static int Log2(int powerOfTwo) => System.Numerics.BitOperations.Log2((uint)powerOfTwo);
}
