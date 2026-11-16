using System.Runtime.CompilerServices;

namespace Indiko.Imaging.Formats.Jpeg;

/// <summary>
/// Entropy-codes one scan. The scan's units (MCUs, or blocks in a single-component scan) are
/// cut into restart intervals that are counted and coded in parallel and joined with RST markers.
/// </summary>
internal sealed class JpegScanEncoder
{
    private readonly JpegScan _scan;
    private readonly ScanUnits _units;
    private readonly int _interval;
    private readonly int _threads;

    public JpegScanEncoder(JpegScan scan, ScanUnits units, int interval, int threads)
    {
        _scan = scan;
        _units = units;
        _interval = interval;
        _threads = threads;
    }

    /// <summary>The blocks of a scan in coding order, grouped into units.</summary>
    internal sealed class ScanUnits
    {
        public required int[] UnitStart { get; init; } // index into Blocks of each unit, plus one past the end

        public required (short[] Coefficients, int Offset, int Table)[] Blocks { get; init; }

        public required int UnitsPerRow { get; init; }

        public int Count => UnitStart.Length - 1;
    }

    public static ScanUnits Units(JpegScan scan, JpegFrameComponent[] components, short[][] coefficients, int mcusX, int mcusY, int width, int height)
    {
        var starts = new List<int>();
        var blocks = new List<(short[], int, int)>();
        var hMax = components.Max(c => c.H);
        var vMax = components.Max(c => c.V);
        int unitsPerRow;

        if (scan.Components.Length == 1)
        {
            // Non-interleaved (T.81 A.2.2): only the blocks that hold real samples of the component.
            var ci = scan.Components[0];
            var c = components[ci];
            var blocksPerLine = mcusX * c.H;
            var componentWidth = (width * c.H + hMax - 1) / hMax;
            var componentHeight = (height * c.V + vMax - 1) / vMax;
            var columns = (componentWidth + 7) / 8;
            var rows = (componentHeight + 7) / 8;
            unitsPerRow = columns;
            for (var by = 0; by < rows; by++)
            {
                for (var bx = 0; bx < columns; bx++)
                {
                    starts.Add(blocks.Count);
                    blocks.Add((coefficients[ci], (by * blocksPerLine + bx) * 64, JpegScan.TableIndex(ci, components)));
                }
            }
        }
        else
        {
            unitsPerRow = mcusX;
            for (var my = 0; my < mcusY; my++)
            {
                for (var mx = 0; mx < mcusX; mx++)
                {
                    starts.Add(blocks.Count);
                    foreach (var ci in scan.Components)
                    {
                        var c = components[ci];
                        var blocksPerLine = mcusX * c.H;
                        for (var v = 0; v < c.V; v++)
                        {
                            for (var h = 0; h < c.H; h++)
                            {
                                blocks.Add((coefficients[ci], ((my * c.V + v) * blocksPerLine + mx * c.H + h) * 64, JpegScan.TableIndex(ci, components)));
                            }
                        }
                    }
                }
            }
        }

        starts.Add(blocks.Count);
        return new ScanUnits { UnitStart = [.. starts], Blocks = [.. blocks], UnitsPerRow = unitsPerRow };
    }

    private int Intervals => _interval > 0 ? (_units.Count + _interval - 1) / _interval : 1;

    private (int First, int End) Range(int interval) =>
        _interval > 0 ? (interval * _interval, Math.Min(_units.Count, (interval + 1) * _interval)) : (0, _units.Count);

    /// <summary>Count symbols over the whole scan and build optimal tables.</summary>
    public (HuffmanEncodeTable?[] Dc, HuffmanEncodeTable?[] Ac) BuildTables()
    {
        var dc = new long[2][];
        var ac = new long[2][];
        for (var i = 0; i < 2; i++)
        {
            dc[i] = new long[256];
            ac[i] = new long[256];
        }

        var gate = new object();
        Parallel.For(0, Intervals, new ParallelOptions { MaxDegreeOfParallelism = _threads }, () => new Counter(), (i, _, counter) =>
        {
            var (first, end) = Range(i);
            Code(ref counter, first, end);
            return counter;
        }, counter =>
        {
            lock (gate)
            {
                for (var t = 0; t < 2; t++)
                {
                    for (var s = 0; s < 256; s++)
                    {
                        dc[t][s] += counter.Dc[t][s];
                        ac[t][s] += counter.Ac[t][s];
                    }
                }
            }
        });

        var used = _units.Blocks.Select(b => b.Table).Distinct().ToArray();
        var dcTables = new HuffmanEncodeTable?[2];
        var acTables = new HuffmanEncodeTable?[2];
        foreach (var t in used)
        {
            if (_scan.IsDc)
            {
                dcTables[t] = HuffmanEncodeTable.Optimal(dc[t]);
            }

            if (_scan.End > 0)
            {
                acTables[t] = HuffmanEncodeTable.Optimal(ac[t]);
            }
        }

        return (dcTables, acTables);
    }

    /// <summary>Code the scan's entropy-coded data into <paramref name="destination"/>.</summary>
    public void Encode(HuffmanEncodeTable?[] dc, HuffmanEncodeTable?[] ac, Stream destination)
    {
        var count = Intervals;
        var parts = new byte[count][];
        Parallel.For(0, count, new ParallelOptions { MaxDegreeOfParallelism = _threads }, i =>
        {
            var (first, end) = Range(i);
            var writer = new Writer(new JpegBitWriter((end - first) * 64), dc, ac);
            Code(ref writer, first, end);
            writer.Bits.Flush();
            parts[i] = writer.Bits.Written.ToArray();
        });

        for (var i = 0; i < count; i++)
        {
            destination.Write(parts[i]);
            if (i < count - 1)
            {
                destination.Write([0xFF, (byte)(0xD0 + (i & 7))]);
            }
        }
    }

    /// <summary>Where coded symbols go: counted for statistics, or written.</summary>
    private interface ISink
    {
        void Symbol(int table, bool isDc, int symbol);

        void Bits(int value, int length);
    }

    private struct Counter : ISink
    {
        public Counter()
        {
        }

        public long[][] Dc { get; } = [new long[256], new long[256]];

        public long[][] Ac { get; } = [new long[256], new long[256]];

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public readonly void Symbol(int table, bool isDc, int symbol) => (isDc ? Dc : Ac)[table][symbol]++;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public readonly void Bits(int value, int length)
        {
        }
    }

    private readonly struct Writer(JpegBitWriter bits, HuffmanEncodeTable?[] dc, HuffmanEncodeTable?[] ac) : ISink
    {
        public JpegBitWriter Bits { get; } = bits;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Symbol(int table, bool isDc, int symbol) => Bits.WriteCode((isDc ? dc : ac)[table]!, symbol);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        void ISink.Bits(int value, int length) => Bits.Write(value, length);
    }

    /// <summary>Code units [first, end): one restart interval, so predictions start fresh.</summary>
    private void Code<TSink>(ref TSink sink, int first, int end)
        where TSink : struct, ISink
    {
        Span<int> predictors = stackalloc int[4];
        var tableOfPredictor = new Dictionary<short[], int>(ReferenceEqualityComparer.Instance);
        var eobRun = 0;
        var start = _scan.Start;
        var stop = _scan.End;
        var sequential = start == 0 && stop == 63;
        var natural = JpegConstants.NaturalOrder;

        for (var u = first; u < end; u++)
        {
            for (var b = _units.UnitStart[u]; b < _units.UnitStart[u + 1]; b++)
            {
                var (coefficients, offset, table) = _units.Blocks[b];
                var block = coefficients.AsSpan(offset, 64);

                if (start == 0)
                {
                    // DC: difference to the previous block of the same component.
                    if (!tableOfPredictor.TryGetValue(coefficients, out var p))
                    {
                        p = tableOfPredictor.Count;
                        tableOfPredictor[coefficients] = p;
                    }

                    var diff = block[0] - predictors[p];
                    predictors[p] = block[0];
                    var size = JpegBitWriter.Size(diff);
                    sink.Symbol(table, true, size);
                    if (size > 0)
                    {
                        sink.Bits(diff < 0 ? diff - 1 : diff, size);
                    }
                }

                if (stop == 0)
                {
                    continue;
                }

                var from = Math.Max(1, start);
                var run = 0;
                for (var k = from; k <= stop; k++)
                {
                    int v = block[natural[k]];
                    if (v == 0)
                    {
                        run++;
                        continue;
                    }

                    if (!sequential && eobRun > 0)
                    {
                        EmitEobRun(ref sink, table, ref eobRun);
                    }

                    while (run > 15)
                    {
                        sink.Symbol(table, false, 0xF0);
                        run -= 16;
                    }

                    var size = JpegBitWriter.Size(v);
                    sink.Symbol(table, false, (run << 4) | size);
                    sink.Bits(v < 0 ? v - 1 : v, size);
                    run = 0;
                }

                if (run > 0)
                {
                    if (sequential)
                    {
                        sink.Symbol(table, false, 0x00);
                    }
                    else if (++eobRun == 0x7FFF)
                    {
                        EmitEobRun(ref sink, table, ref eobRun);
                    }
                }
            }
        }

        if (eobRun > 0)
        {
            EmitEobRun(ref sink, _units.Blocks[_units.UnitStart[first]].Table, ref eobRun);
        }
    }

    private static void EmitEobRun<TSink>(ref TSink sink, int table, ref int eobRun)
        where TSink : struct, ISink
    {
        var bits = JpegBitWriter.Size(eobRun) - 1;
        sink.Symbol(table, false, bits << 4);
        if (bits > 0)
        {
            sink.Bits(eobRun, bits);
        }

        eobRun = 0;
    }
}
