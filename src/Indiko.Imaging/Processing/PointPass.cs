using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using Indiko.Imaging.Conversion;
using Indiko.Imaging.Memory;

namespace Indiko.Imaging.Processing;

/// <summary>
/// Consecutive point steps fused into one traversal. Curves compose into lookup tables, matrices
/// multiply into one matrix, and every row goes through all stages before the next row starts.
/// </summary>
internal sealed class PointPass : Pass
{
    private const int Chunk = 256;
    private const int FloatLutSegments = 4096;

    private readonly Stage[] _stages;

    public PointPass(IReadOnlyList<PointStep> steps)
    {
        var stages = new List<Stage>();
        foreach (var step in steps)
        {
            switch (step)
            {
                case CurveStep curve when stages.Count > 0 && stages[^1] is CurveStage previous:
                    previous.Functions.Add(curve.Function);
                    break;
                case CurveStep curve:
                    stages.Add(new CurveStage([curve.Function]));
                    break;
                case MatrixStep matrix when stages.Count > 0 && stages[^1] is MatrixStage previous:
                    stages[^1] = new MatrixStage(ColorMatrix.Then(previous.Matrix, matrix.Matrix));
                    break;
                case MatrixStep matrix:
                    stages.Add(new MatrixStage(matrix.Matrix));
                    break;
                case RowFunctionStep function:
                    stages.Add(new FunctionStage(function.Function));
                    break;
                default:
                    throw new NotSupportedException(step.GetType().Name);
            }
        }

        foreach (var stage in stages)
        {
            stage.Compile();
        }

        _stages = [.. stages];
    }

    public override PixelBuffer Run(PassContext context, PixelBuffer source, bool mayModify)
    {
        var format = source.Format;
        var destination = mayModify ? source : context.Allocate(source.Width, source.Height, format);
        var width = source.Width;
        var height = source.Height;
        var bytePath = format.Component == ComponentType.U8 && !format.Premultiplied;

        context.ForBands(source.Height, (long)width * _stages.Length * 4, (from, to) =>
        {
            float[]? scratch = bytePath && _stages.All(s => s is CurveStage) ? null : new float[Chunk * 4];
            for (var y = from; y < to; y++)
            {
                var input = source.GetRow(y);
                var output = destination.GetRow(y);
                if (bytePath)
                {
                    RunBytes(format, input, output, width, height, y, scratch);
                }
                else
                {
                    RunFloats(format, input, output, width, height, y, scratch!);
                }
            }
        });

        return destination;
    }

    /// <summary>8-bit straight-alpha storage: curves on bytes until the first matrix, floats after it.</summary>
    private void RunBytes(PixelFormat format, Span<byte> input, Span<byte> output, int width, int height, int y, float[]? scratch)
    {
        var bpp = format.BytesPerPixel;
        var alpha = format.AlphaIndex;
        var firstMatrix = Array.FindIndex(_stages, s => s is not CurveStage);

        // Curves before the first other stage run on the bytes directly; a fused run of curves is one table.
        var leading = firstMatrix < 0 ? _stages.Length : firstMatrix;
        if (leading == 0)
        {
            if (!Unsafe.AreSame(ref MemoryMarshal.GetReference(input), ref MemoryMarshal.GetReference(output)))
            {
                input.CopyTo(output);
            }
        }

        for (var s = 0; s < leading; s++)
        {
            var lut = ((CurveStage)_stages[s]).Lut8!;
            ApplyLut8(s == 0 ? input : output, output, lut, bpp, alpha);
        }

        if (firstMatrix < 0)
        {
            return;
        }

        var codec = PixelConverter.CodecFor(format);
        var rgbaFast = format == PixelFormat.Rgba8;
        var floats = scratch!.AsSpan();
        for (var done = 0; done < width; done += Chunk)
        {
            var n = Math.Min(Chunk, width - done);
            var chunk = floats[..(n * 4)];
            var bytes = output.Slice(done * bpp, n * bpp);
            if (rgbaFast)
            {
                FastPaths.U8ToF32x4(bytes, MemoryMarshal.AsBytes(chunk), n);
            }
            else
            {
                codec.ToRgbaF(bytes, chunk, n);
            }

            var position = new RowPosition(done, y, width, height);
            for (var s = firstMatrix; s < _stages.Length; s++)
            {
                _stages[s].Apply(chunk, position);
            }

            if (rgbaFast)
            {
                FastPaths.F32ToU8x4(MemoryMarshal.AsBytes(chunk), bytes, n);
            }
            else
            {
                codec.FromRgbaF(chunk, bytes, n);
            }
        }
    }

    /// <summary>Every other storage: through straight float RGBA.</summary>
    private void RunFloats(PixelFormat format, Span<byte> input, Span<byte> output, int width, int height, int y, float[] scratch)
    {
        var codec = PixelConverter.CodecFor(format);
        var bpp = format.BytesPerPixel;
        var floats = scratch.AsSpan();
        for (var done = 0; done < width; done += Chunk)
        {
            var n = Math.Min(Chunk, width - done);
            var chunk = floats[..(n * 4)];
            codec.ToRgbaF(input.Slice(done * bpp, n * bpp), chunk, n);
            if (format.Premultiplied)
            {
                PixelConverter.Unpremultiply(chunk);
            }

            var position = new RowPosition(done, y, width, height);
            foreach (var stage in _stages)
            {
                stage.Apply(chunk, position);
            }

            if (format.Premultiplied)
            {
                PixelConverter.Premultiply(chunk);
            }

            codec.FromRgbaF(chunk, output.Slice(done * bpp, n * bpp), n);
        }
    }

    private static void ApplyLut8(ReadOnlySpan<byte> input, Span<byte> output, byte[] lut, int bpp, int alphaIndex)
    {
        ref var l = ref MemoryMarshal.GetArrayDataReference(lut);
        ref var s = ref MemoryMarshal.GetReference(input);
        ref var d = ref MemoryMarshal.GetReference(output);
        var length = input.Length;
        switch (bpp, alphaIndex)
        {
            case (4, 3):
                for (var i = 0; i < length; i += 4)
                {
                    Unsafe.Add(ref d, i) = Unsafe.Add(ref l, Unsafe.Add(ref s, i));
                    Unsafe.Add(ref d, i + 1) = Unsafe.Add(ref l, Unsafe.Add(ref s, i + 1));
                    Unsafe.Add(ref d, i + 2) = Unsafe.Add(ref l, Unsafe.Add(ref s, i + 2));
                    Unsafe.Add(ref d, i + 3) = Unsafe.Add(ref s, i + 3);
                }

                break;
            case (2, 1):
                for (var i = 0; i < length; i += 2)
                {
                    Unsafe.Add(ref d, i) = Unsafe.Add(ref l, Unsafe.Add(ref s, i));
                    Unsafe.Add(ref d, i + 1) = Unsafe.Add(ref s, i + 1);
                }

                break;
            case (1, 0):
                // Alpha only: colour curves do nothing.
                if (!Unsafe.AreSame(ref s, ref d))
                {
                    input.CopyTo(output);
                }

                break;
            default:
                // Rgb8 and Gray8: every byte is colour.
                for (var i = 0; i < length; i++)
                {
                    Unsafe.Add(ref d, i) = Unsafe.Add(ref l, Unsafe.Add(ref s, i));
                }

                break;
        }
    }

    private abstract class Stage
    {
        public abstract void Compile();

        /// <summary>Apply to straight float RGBA lying at <paramref name="position"/>.</summary>
        public abstract void Apply(Span<float> rgba, RowPosition position);
    }

    private sealed class CurveStage(List<Func<float, float>> functions) : Stage
    {
        public List<Func<float, float>> Functions { get; } = functions;

        public byte[]? Lut8 { get; private set; }

        private float[] _lut = [];

        public override void Compile()
        {
            Lut8 = new byte[256];
            for (var v = 0; v < 256; v++)
            {
                // The same input value the float path sees (8-bit to float multiplies by 1/255), so
                // the byte and float paths round identically at half-way points.
                Lut8[v] = (byte)(Evaluate(v * (1f / 255f)) * 255f + 0.5f);
            }

            _lut = new float[FloatLutSegments + 2];
            for (var i = 0; i <= FloatLutSegments; i++)
            {
                _lut[i] = Evaluate((float)i / FloatLutSegments);
            }

            _lut[FloatLutSegments + 1] = _lut[FloatLutSegments];
        }

        private float Evaluate(float x)
        {
            foreach (var f in Functions)
            {
                x = Clamp01(f(x));
            }

            return x;
        }

        public override void Apply(Span<float> rgba, RowPosition position)
        {
            for (var i = 0; i < rgba.Length; i += 4)
            {
                rgba[i] = Lookup(rgba[i]);
                rgba[i + 1] = Lookup(rgba[i + 1]);
                rgba[i + 2] = Lookup(rgba[i + 2]);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private float Lookup(float v)
        {
            var x = Clamp01(v) * FloatLutSegments;
            var i = (int)x;
            var t = x - i;
            return _lut[i] + (_lut[i + 1] - _lut[i]) * t;
        }
    }

    private sealed class MatrixStage(ColorMatrix matrix) : Stage
    {
        public ColorMatrix Matrix { get; } = matrix;

        private Vector128<float> _c0, _c1, _c2, _c3, _offset;

        public override void Compile()
        {
            var m = Matrix;
            _c0 = Vector128.Create(m.M11, m.M21, m.M31, m.M41);
            _c1 = Vector128.Create(m.M12, m.M22, m.M32, m.M42);
            _c2 = Vector128.Create(m.M13, m.M23, m.M33, m.M43);
            _c3 = Vector128.Create(m.M14, m.M24, m.M34, m.M44);
            _offset = Vector128.Create(m.O1, m.O2, m.O3, m.O4);
        }

        public override void Apply(Span<float> rgba, RowPosition position)
        {
            ref var p = ref MemoryMarshal.GetReference(rgba);
            for (var i = 0; i < rgba.Length; i += 4)
            {
                var v = Vector128.LoadUnsafe(ref p, (nuint)i);
                var r = _offset
                    + _c0 * Vector128.Create(v.GetElement(0))
                    + _c1 * Vector128.Create(v.GetElement(1))
                    + _c2 * Vector128.Create(v.GetElement(2))
                    + _c3 * Vector128.Create(v.GetElement(3));
                r.StoreUnsafe(ref p, (nuint)i);
            }
        }
    }

    private sealed class FunctionStage(PixelRowFunction function) : Stage
    {
        public override void Compile()
        {
        }

        public override void Apply(Span<float> rgba, RowPosition position) =>
            function(MemoryMarshal.Cast<float, RgbaF>(rgba), position);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float Clamp01(float v) => v < 0 ? 0 : v > 1 ? 1 : v;
}
