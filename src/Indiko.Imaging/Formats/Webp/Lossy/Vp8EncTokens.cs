using System.Runtime.CompilerServices;

namespace Indiko.Imaging.Formats.Webp.Lossy;

/// <summary>Receives the bools of the token tree: counted for statistics, or written.</summary>
internal interface IVp8EncTokenSink
{
    /// <summary>A bool at a coefficient probability (index into the 4 × 8 × 3 × 11 table).</summary>
    void Tree(int bit, int probIndex);

    /// <summary>A bool at a fixed probability (extra bits and signs).</summary>
    void Fixed(int bit, int probability);
}

/// <summary>
/// The bools of one macroblock row's tokens, recorded while the row is decided so that writing
/// the partition is only arithmetic coding. Each entry is the bit (bit 15) and either a
/// coefficient probability index (bit 14 clear) or a fixed probability (bit 14 set, low 8 bits).
/// </summary>
internal sealed class Vp8EncTokenBuffer
{
    public ushort[] Data = new ushort[1024];
    public int Count;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Add(int entry)
    {
        if (Count == Data.Length)
        {
            Array.Resize(ref Data, Data.Length * 2);
        }

        Data[Count++] = (ushort)entry;
    }
}

/// <summary>Counts the zeros and ones each coefficient probability sees, and records the bools.</summary>
internal unsafe readonly struct Vp8EncRecordingSink(int* counts, Vp8EncTokenBuffer buffer) : IVp8EncTokenSink
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Tree(int bit, int probIndex)
    {
        counts[probIndex * 2 + bit]++;
        buffer.Add((bit << 15) | probIndex);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Fixed(int bit, int probability) => buffer.Add((bit << 15) | 0x4000 | probability);
}

/// <summary>The coefficient token syntax of RFC 6386, section 13.</summary>
internal static unsafe class Vp8EncTokens
{
    /// <summary>
    /// Codes one block's levels (zigzag order) from <paramref name="first"/> with the given block
    /// type and neighbour context; returns 1 when any level is non-zero (the context it leaves).
    /// </summary>
    public static int CodeBlock<TSink>(ref TSink sink, short* levels, int first, int type, int ctx)
        where TSink : struct, IVp8EncTokenSink
    {
        var last = 15;
        while (last >= first && levels[last] == 0)
        {
            last--;
        }

        var bands = Vp8EncTables.Bands;
        var typeBase = type * 8;
        var n = first;
        var idx = ((typeBase + bands[n]) * 3 + ctx) * 11;
        if (last < first)
        {
            sink.Tree(0, idx);
            return 0;
        }

        var afterZero = false;
        while (true)
        {
            int v = levels[n];
            var a = v < 0 ? -v : v;
            if (!afterZero)
            {
                sink.Tree(1, idx);
            }

            if (a == 0)
            {
                sink.Tree(0, idx + 1);
                afterZero = true;
                n++;
                idx = (typeBase + bands[n]) * 33;
                continue;
            }

            sink.Tree(1, idx + 1);
            if (a == 1)
            {
                sink.Tree(0, idx + 2);
            }
            else
            {
                sink.Tree(1, idx + 2);
                if (a <= 4)
                {
                    sink.Tree(0, idx + 3);
                    if (a == 2)
                    {
                        sink.Tree(0, idx + 4);
                    }
                    else
                    {
                        sink.Tree(1, idx + 4);
                        sink.Tree(a == 4 ? 1 : 0, idx + 5);
                    }
                }
                else
                {
                    sink.Tree(1, idx + 3);
                    if (a <= 10)
                    {
                        sink.Tree(0, idx + 6);
                        if (a <= 6)
                        {
                            sink.Tree(0, idx + 7);
                            sink.Fixed(a - 5, 159);
                        }
                        else
                        {
                            sink.Tree(1, idx + 7);
                            Extra(ref sink, a - 7, Vp8EncTables.Cat2Probs);
                        }
                    }
                    else
                    {
                        sink.Tree(1, idx + 6);
                        if (a <= 34)
                        {
                            sink.Tree(0, idx + 8);
                            if (a <= 18)
                            {
                                sink.Tree(0, idx + 9);
                                Extra(ref sink, a - 11, Vp8EncTables.Cat3Probs);
                            }
                            else
                            {
                                sink.Tree(1, idx + 9);
                                Extra(ref sink, a - 19, Vp8EncTables.Cat4Probs);
                            }
                        }
                        else
                        {
                            sink.Tree(1, idx + 8);
                            if (a <= 66)
                            {
                                sink.Tree(0, idx + 10);
                                Extra(ref sink, a - 35, Vp8EncTables.Cat5Probs);
                            }
                            else
                            {
                                sink.Tree(1, idx + 10);
                                Extra(ref sink, a - 67, Vp8EncTables.Cat6Probs);
                            }
                        }
                    }
                }
            }

            sink.Fixed(v < 0 ? 1 : 0, 128);
            afterZero = false;
            n++;
            var next = a == 1 ? 1 : 2;
            if (n > last)
            {
                if (n < 16)
                {
                    sink.Tree(0, ((typeBase + bands[n]) * 3 + next) * 11);
                }

                return 1;
            }

            idx = ((typeBase + bands[n]) * 3 + next) * 11;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Extra<TSink>(ref TSink sink, int value, ReadOnlySpan<byte> probs)
        where TSink : struct, IVp8EncTokenSink
    {
        for (var i = 0; i < probs.Length; i++)
        {
            sink.Fixed((value >> (probs.Length - 1 - i)) & 1, probs[i]);
        }
    }
}
