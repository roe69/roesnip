using System;

namespace RoeSnip.Core.Recording.Gif;

/// <summary>Temporal palette stability: turns the PREVIOUS frame's palette into the next one instead of
/// building a fresh octree, so an unchanged colour keeps the same entry (same index, same value) from
/// frame to frame - a fresh octree reorders and re-averages every entry whenever the changed set shifts,
/// which shows as shimmer in repainted regions.
///
/// Works on a 5-5-5 bucket histogram of the painted pixels (the same bucketing the nearest-colour LUT
/// uses), never on the pixels themselves, then: (1) assigns every occupied bucket to its nearest old
/// entry, (2) while a bucket is uncovered (Chebyshev error above the tolerance) re-aims an unused entry
/// at it - else grows the palette up to the cap, else replaces the lightest entry if the bucket outweighs
/// it, (3) a couple of k-means passes that only move an entry when its weighted mean drifted by more than
/// <see cref="MoveHysteresis"/>, so well-covered entries stay put. Entries keep their indices; unused
/// entries stay as they were (the palette size never shrinks, so the transparent index is stable too).
///
/// All scratch is fixed-size and allocated once; nothing allocates per frame.</summary>
public sealed class GifPaletteSeeder
{
    private const int Buckets = 32768;
    private const int MaxEntries = 255;
    /// <summary>An entry only moves when its assigned buckets' weighted mean is further than this
    /// (Chebyshev) from it.</summary>
    private const int MoveHysteresis = 2;
    private const int KMeansPasses = 2;
    /// <summary>Bound on occupied buckets x palette entries per frame; beyond it (noise-like content)
    /// seeding costs more than it gives and the caller uses the octree.</summary>
    private const long MaxWork = 2_000_000;

    private readonly int[] _bucketCount = new int[Buckets];
    private readonly long[] _bucketSumB = new long[Buckets];
    private readonly long[] _bucketSumG = new long[Buckets];
    private readonly long[] _bucketSumR = new long[Buckets];

    // Indexed by occupied-bucket ordinal (0..n-1).
    private readonly int[] _occupied = new int[Buckets];
    private readonly byte[] _meanB = new byte[Buckets];
    private readonly byte[] _meanG = new byte[Buckets];
    private readonly byte[] _meanR = new byte[Buckets];
    private readonly int[] _weight = new int[Buckets];
    private readonly int[] _assign = new int[Buckets];
    private readonly double[] _dist = new double[Buckets];
    private readonly int[] _cheb = new int[Buckets];

    // Indexed by palette entry.
    private readonly long[] _entryWeight = new long[MaxEntries];
    private readonly long[] _entrySumB = new long[MaxEntries];
    private readonly long[] _entrySumG = new long[MaxEntries];
    private readonly long[] _entrySumR = new long[MaxEntries];

    /// <summary>Updates <paramref name="paletteBgr"/> in place (B,G,R triples) from its
    /// <paramref name="colorCount"/> current entries to fit <paramref name="paintedPixelsBgra"/>, and
    /// returns the new entry count (&gt;= colorCount, &lt;= <paramref name="maxColors"/>), or -1 when
    /// seeding does not apply (no previous palette, no pixels, or too much work) - the caller then
    /// builds a fresh octree palette and the buffer content is unspecified.
    /// <paramref name="tolerance"/> is the per-channel error under which a colour counts as covered.</summary>
    public int Seed(ReadOnlySpan<byte> paintedPixelsBgra, byte[] paletteBgr, int colorCount, int maxColors, int tolerance)
    {
        Prepare(paintedPixelsBgra, maxColors);
        return Seed(paletteBgr, colorCount, maxColors, tolerance);
    }

    /// <summary>The half that does not need the previous palette: the histogram. False = seeding will not
    /// apply to this frame whatever that palette is, the caller needs a fresh one.</summary>
    public bool Prepare(ReadOnlySpan<byte> paintedPixelsBgra, int maxColors)
    {
        ClearHistogram();
        if (maxColors > MaxEntries || paintedPixelsBgra.Length < 4) return false;
        _prepared = BuildHistogram(paintedPixelsBgra);
        return (long)_prepared * maxColors <= MaxWork;
    }

    private int _prepared;

    /// <summary><see cref="Seed(ReadOnlySpan{byte}, byte[], int, int, int)"/> on the prepared histogram.</summary>
    public int Seed(byte[] paletteBgr, int colorCount, int maxColors, int tolerance)
    {
        int n = _prepared;
        if (colorCount <= 0 || colorCount > maxColors || n == 0 || (long)n * maxColors > MaxWork)
        {
            return -1;
        }
        {

            for (int i = 0; i < n; i++)
            {
                AssignNearest(i, paletteBgr, colorCount);
            }

            // Cover uncovered colours. Each round places one entry, so rounds are bounded by twice the
            // palette cap even if replacements keep ping-ponging.
            for (int round = 0; round < maxColors * 2; round++)
            {
                int worst = -1;
                double worstScore = 0;
                for (int i = 0; i < n; i++)
                {
                    if (_cheb[i] > tolerance)
                    {
                        double score = _weight[i] * _dist[i];
                        if (score > worstScore)
                        {
                            worstScore = score;
                            worst = i;
                        }
                    }
                }
                if (worst < 0)
                {
                    break;
                }

                ComputeEntryWeights(n, colorCount);
                int lightest = 0;
                for (int c = 1; c < colorCount; c++)
                {
                    if (_entryWeight[c] < _entryWeight[lightest])
                    {
                        lightest = c;
                    }
                }

                int slot;
                bool replaced;
                if (_entryWeight[lightest] == 0)
                {
                    slot = lightest;
                    replaced = true;
                }
                else if (colorCount < maxColors)
                {
                    slot = colorCount++;
                    replaced = false;
                }
                else if (_entryWeight[lightest] < _weight[worst])
                {
                    slot = lightest;
                    replaced = true;
                }
                else
                {
                    break; // every entry outweighs the uncovered colour: accept the error
                }

                paletteBgr[slot * 3] = _meanB[worst];
                paletteBgr[slot * 3 + 1] = _meanG[worst];
                paletteBgr[slot * 3 + 2] = _meanR[worst];

                for (int i = 0; i < n; i++)
                {
                    if (replaced && _assign[i] == slot)
                    {
                        AssignNearest(i, paletteBgr, colorCount); // its entry moved away: full search
                    }
                    else
                    {
                        double d = GifColorDistance.RedmeanSquared(_meanB[i], _meanG[i], _meanR[i],
                            paletteBgr[slot * 3], paletteBgr[slot * 3 + 1], paletteBgr[slot * 3 + 2]);
                        if (d < _dist[i])
                        {
                            _assign[i] = slot;
                            _dist[i] = d;
                            _cheb[i] = Chebyshev(i, paletteBgr, slot);
                        }
                    }
                }
            }

            for (int pass = 0; pass < KMeansPasses; pass++)
            {
                ComputeEntryWeights(n, colorCount, accumulateColors: true);
                bool moved = false;
                for (int c = 0; c < colorCount; c++)
                {
                    long w = _entryWeight[c];
                    if (w == 0)
                    {
                        continue;
                    }
                    byte nb = (byte)(_entrySumB[c] / w);
                    byte ng = (byte)(_entrySumG[c] / w);
                    byte nr = (byte)(_entrySumR[c] / w);
                    int po = c * 3;
                    int shift = Math.Max(Math.Abs(nb - paletteBgr[po]), Math.Max(Math.Abs(ng - paletteBgr[po + 1]), Math.Abs(nr - paletteBgr[po + 2])));
                    if (shift > MoveHysteresis)
                    {
                        paletteBgr[po] = nb;
                        paletteBgr[po + 1] = ng;
                        paletteBgr[po + 2] = nr;
                        moved = true;
                    }
                }
                if (!moved)
                {
                    break;
                }
                for (int i = 0; i < n; i++)
                {
                    AssignNearest(i, paletteBgr, colorCount);
                }
            }

            return colorCount;
        }
    }

    private void ClearHistogram()
    {
        for (int i = 0; i < _prepared; i++)
        {
            int bucket = _occupied[i];
            _bucketCount[bucket] = 0;
            _bucketSumB[bucket] = 0;
            _bucketSumG[bucket] = 0;
            _bucketSumR[bucket] = 0;
        }
        _prepared = 0;
    }

    /// <summary>Fills the histogram and the occupied-bucket arrays (bucket mean colour + weight);
    /// returns the occupied count.</summary>
    private int BuildHistogram(ReadOnlySpan<byte> painted)
    {
        int n = 0;
        int pixels = painted.Length / 4;
        for (int p = 0; p < pixels; p++)
        {
            int o = p * 4;
            byte b = painted[o], g = painted[o + 1], r = painted[o + 2];
            int bucket = ((b >> 3) << 10) | ((g >> 3) << 5) | (r >> 3);
            if (_bucketCount[bucket]++ == 0)
            {
                _occupied[n++] = bucket;
            }
            _bucketSumB[bucket] += b;
            _bucketSumG[bucket] += g;
            _bucketSumR[bucket] += r;
        }
        for (int i = 0; i < n; i++)
        {
            int bucket = _occupied[i];
            int c = _bucketCount[bucket];
            _weight[i] = c;
            _meanB[i] = (byte)(_bucketSumB[bucket] / c);
            _meanG[i] = (byte)(_bucketSumG[bucket] / c);
            _meanR[i] = (byte)(_bucketSumR[bucket] / c);
        }
        return n;
    }

    private void AssignNearest(int i, byte[] paletteBgr, int colorCount)
    {
        byte b = _meanB[i], g = _meanG[i], r = _meanR[i];
        int best = 0;
        double bestDist = double.MaxValue;
        for (int c = 0; c < colorCount; c++)
        {
            int po = c * 3;
            double d = GifColorDistance.RedmeanSquared(b, g, r, paletteBgr[po], paletteBgr[po + 1], paletteBgr[po + 2]);
            if (d < bestDist)
            {
                bestDist = d;
                best = c;
                if (d == 0)
                {
                    break;
                }
            }
        }
        _assign[i] = best;
        _dist[i] = bestDist;
        _cheb[i] = Chebyshev(i, paletteBgr, best);
    }

    private int Chebyshev(int i, byte[] paletteBgr, int entry)
    {
        int po = entry * 3;
        return Math.Max(Math.Abs(_meanB[i] - paletteBgr[po]),
            Math.Max(Math.Abs(_meanG[i] - paletteBgr[po + 1]), Math.Abs(_meanR[i] - paletteBgr[po + 2])));
    }

    private void ComputeEntryWeights(int n, int colorCount, bool accumulateColors = false)
    {
        Array.Clear(_entryWeight, 0, colorCount);
        if (accumulateColors)
        {
            Array.Clear(_entrySumB, 0, colorCount);
            Array.Clear(_entrySumG, 0, colorCount);
            Array.Clear(_entrySumR, 0, colorCount);
        }
        for (int i = 0; i < n; i++)
        {
            int c = _assign[i];
            long w = _weight[i];
            _entryWeight[c] += w;
            if (accumulateColors)
            {
                _entrySumB[c] += _meanB[i] * w;
                _entrySumG[c] += _meanG[i] * w;
                _entrySumR[c] += _meanR[i] * w;
            }
        }
    }
}
