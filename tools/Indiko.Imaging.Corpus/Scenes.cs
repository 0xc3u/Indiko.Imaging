namespace Indiko.Imaging.Corpus;

/// <summary>
/// Pictures drawn in code, for benchmark inputs that behave like photographs and documents
/// without being anybody's photograph or document.
/// </summary>
/// <remarks>
/// <para>
/// Determinism is the point: the manifest pins every output file by hash, so the same seed must
/// give the same pixels on every machine. The arithmetic is therefore limited to operations
/// IEEE 754 defines exactly -- add, subtract, multiply, divide, square root. No sine, no
/// exponent, no power: those come from the platform's maths library and differ in the last bit
/// between platforms.
/// </para>
/// <para>
/// Coordinates are normalised to the picture, so one scene can be drawn at any size and the
/// sizes of a multi-resolution icon show the same thing.
/// </para>
/// </remarks>
internal static class Scenes
{
    /// <summary>
    /// A landscape: sky with clouds, an uneven horizon, textured ground, solid objects with hard
    /// edges and shading, and sensor grain. Smooth areas, edges and fine texture in proportions a
    /// codec meets in real photographs. RGB, interleaved, 0..1.
    /// </summary>
    public static float[] Photo(int width, int height, uint seed)
    {
        var rgb = new float[width * height * 3];
        var objects = MakeObjects(seed, 48);

        Parallel.For(0, height, y =>
        {
            var v = (y + 0.5f) / height;
            for (var x = 0; x < width; x++)
            {
                var u = (x + 0.5f) / width;
                Shade(u, v, seed, objects, out var r, out var g, out var b, out var roughness);

                // Surface detail at the scale of a few pixels -- foliage, gravel, fabric -- which is
                // where a photograph's entropy-coded bits go. Without it a codec meets an unrealistically
                // easy picture and its entropy stage is under-measured.
                var micro = (ValueNoise(x / 2.7f, y / 2.7f, seed + 7) - 0.5f) * 0.7f
                    + (ValueNoise(x / 1.3f, y / 1.3f, seed + 8) - 0.5f) * 0.3f;
                var m = 1 + micro * roughness;
                r *= m;
                g *= m;
                b *= m;

                // Grain: about ±2.5 levels of an 8-bit value, independent per pixel and channel.
                var i = (y * width + x) * 3;
                rgb[i + 0] = Clamp01(r + Grain(seed, x, y, 0));
                rgb[i + 1] = Clamp01(g + Grain(seed, x, y, 1));
                rgb[i + 2] = Clamp01(b + Grain(seed, x, y, 2));
            }
        });

        return rgb;
    }

    /// <summary>
    /// Coverage for <see cref="Photo"/>: soft-edged discs of opacity over a transparent field, so
    /// an alpha channel has both large constant areas and gradients. 0..1.
    /// </summary>
    public static float[] Alpha(int width, int height, uint seed)
    {
        var alpha = new float[width * height];
        var discs = MakeObjects(seed ^ 0xA5A5u, 24);

        Parallel.For(0, height, y =>
        {
            var v = (y + 0.5f) / height;
            for (var x = 0; x < width; x++)
            {
                var u = (x + 0.5f) / width;
                var a = 0.15f;
                foreach (var d in discs)
                {
                    var dx = u - d.X;
                    var dy = (v - d.Y) * height / width;
                    var dist = MathF.Sqrt(dx * dx + dy * dy);
                    var edge = Clamp01((d.Size - dist) / (d.Size * 0.35f));
                    a = a + (1 - a) * edge * d.Opacity;
                }

                alpha[y * width + x] = Clamp01(a);
            }
        });

        return alpha;
    }

    /// <summary>
    /// A printed page: margins, lines of words, each word a run of glyph-like strokes. One bit per
    /// pixel, true for ink. The material fax compression and bilevel formats exist for.
    /// </summary>
    public static bool[] Document(int width, int height, uint seed)
    {
        var ink = new bool[width * height];
        var rng = new Rng(seed);
        var margin = width / 10;
        var lineHeight = height / 60;
        var xHeight = lineHeight * 5 / 9;

        for (var top = margin; top + lineHeight < height - margin; top += lineHeight)
        {
            if (rng.Next(12) == 0)
            {
                continue; // paragraph break
            }

            var x = margin;
            var end = width - margin - (rng.Next(8) == 0 ? width / 3 : 0);
            while (x < end)
            {
                var word = 3 + rng.Next(9);
                for (var c = 0; c < word && x < end; c++)
                {
                    var glyph = xHeight * (4 + rng.Next(3)) / 6;
                    DrawGlyph(ink, width, x, top + lineHeight - xHeight, glyph, xHeight, rng.Next(64), rng.Next(4) == 0);
                    x += glyph + xHeight / 6;
                }

                x += xHeight;
            }
        }

        return ink;
    }

    /// <summary>
    /// One frame of a short loop: a gradient backdrop and discs moving across it. Mostly
    /// unchanged between frames, as in real animations. RGB, interleaved, 0..1.
    /// </summary>
    public static float[] AnimationFrame(int width, int height, int frame, int frameCount, uint seed)
    {
        var rgb = new float[width * height * 3];
        var rng = new Rng(seed);
        var movers = Enumerable.Range(0, 6).Select(_ => (
            X: rng.NextFloat(), Y: rng.NextFloat(), Dx: rng.NextFloat() - 0.5f, Dy: rng.NextFloat() - 0.5f,
            R: 0.04f + rng.NextFloat() * 0.08f, Color: (rng.NextFloat(), rng.NextFloat(), rng.NextFloat()))).ToArray();
        var t = (float)frame / frameCount;

        for (var y = 0; y < height; y++)
        {
            var v = (y + 0.5f) / height;
            for (var x = 0; x < width; x++)
            {
                var u = (x + 0.5f) / width;
                var r = 0.1f + 0.5f * u;
                var g = 0.2f + 0.4f * v;
                var b = 0.6f - 0.3f * u * v;
                foreach (var m in movers)
                {
                    var cx = Wrap(m.X + m.Dx * t);
                    var cy = Wrap(m.Y + m.Dy * t);
                    var dx = u - cx;
                    var dy = (v - cy) * height / width;
                    if (dx * dx + dy * dy < m.R * m.R)
                    {
                        (r, g, b) = m.Color;
                    }
                }

                var i = (y * width + x) * 3;
                rgb[i] = r;
                rgb[i + 1] = g;
                rgb[i + 2] = b;
            }
        }

        return rgb;
    }

    private readonly record struct SceneObject(float X, float Y, float Size, float R, float G, float B, bool Round, float Opacity);

    private static SceneObject[] MakeObjects(uint seed, int count)
    {
        var rng = new Rng(seed * 2654435761u + 17);
        return Enumerable.Range(0, count)
            .Select(_ => new SceneObject(
                rng.NextFloat(),
                0.35f + rng.NextFloat() * 0.6f,
                0.01f + rng.NextFloat() * rng.NextFloat() * 0.12f,
                rng.NextFloat(),
                rng.NextFloat(),
                rng.NextFloat(),
                rng.Next(3) != 0,
                0.5f + rng.NextFloat() * 0.5f))
            .ToArray();
    }

    private static void Shade(float u, float v, uint seed, SceneObject[] objects, out float r, out float g, out float b, out float roughness)
    {
        var horizon = 0.42f + 0.10f * (Fbm(u * 3, 0.5f, seed + 1, 5) - 0.5f);
        if (v < horizon)
        {
            // Sky: deep blue at the top to pale at the horizon, with clouds.
            var s = v / horizon;
            r = 0.22f + 0.50f * s;
            g = 0.42f + 0.42f * s;
            b = 0.82f + 0.12f * s;
            roughness = 0.06f;
            var cloud = Clamp01((Fbm(u * 4, v * 8, seed + 2, 6) - 0.52f) * 3.2f);
            r += (0.97f - r) * cloud;
            g += (0.97f - g) * cloud;
            b += (0.98f - b) * cloud;
        }
        else
        {
            // Ground: three materials chosen by low-frequency noise, fine texture on top, haze with distance.
            var depth = (v - horizon) / (1 - horizon);
            var region = Fbm(u * 2.5f, depth * 2.5f, seed + 3, 4);
            var texture = Fbm(u * 64 * (0.3f + depth), v * 96, seed + 4, 4) - 0.5f;
            if (region < 0.45f)
            {
                (r, g, b) = (0.22f, 0.45f, 0.16f);
            }
            else if (region < 0.6f)
            {
                (r, g, b) = (0.50f, 0.38f, 0.22f);
            }
            else
            {
                (r, g, b) = (0.78f, 0.70f, 0.42f);
            }

            roughness = 0.7f + 0.4f * depth;
            var detail = 1 + texture * 0.6f;
            var haze = (1 - depth) * 0.35f;
            r = r * detail + (0.70f - r * detail) * haze;
            g = g * detail + (0.78f - g * detail) * haze;
            b = b * detail + (0.86f - b * detail) * haze;
        }

        // Objects with hard edges; the round ones lit from the upper left.
        foreach (var o in objects)
        {
            var dx = u - o.X;
            var dy = v - o.Y;
            if (o.Round)
            {
                var d2 = (dx * dx + dy * dy) / (o.Size * o.Size);
                if (d2 < 1)
                {
                    var light = 0.35f + 0.65f * Clamp01(MathF.Sqrt(1 - d2) - (dx + dy) / o.Size * 0.4f);
                    r = o.R * light;
                    g = o.G * light;
                    b = o.B * light;
                    roughness = 0.3f;
                }
            }
            else if (MathF.Abs(dx) < o.Size * 1.4f && MathF.Abs(dy) < o.Size * 0.7f)
            {
                var stripe = ((int)((dx + o.Size * 1.4f) / o.Size * 6) & 1) == 0 ? 1f : 0.8f;
                r = o.R * stripe;
                g = o.G * stripe;
                b = o.B * stripe;
                roughness = 0.4f;
            }
        }
    }

    private static void DrawGlyph(bool[] ink, int width, int left, int top, int glyphWidth, int glyphHeight, int shape, bool ascender)
    {
        var stroke = Math.Max(1, glyphHeight / 7);
        var y0 = ascender ? top - glyphHeight / 2 : top;
        for (var y = y0; y < top + glyphHeight; y++)
        {
            for (var x = left; x < left + glyphWidth; x++)
            {
                var gx = x - left;
                var gy = y - top;
                var vertical = gx < stroke || ((shape & 1) != 0 && gx >= glyphWidth - stroke);
                var bar = gy >= 0 && (((shape & 2) != 0 && gy < stroke) || ((shape & 4) != 0 && Math.Abs(gy - glyphHeight / 2) < stroke / 2 + 1)
                    || ((shape & 8) != 0 && gy >= glyphHeight - stroke));
                var diagonal = (shape & 48) == 48 && gy >= 0 && Math.Abs(gx * glyphHeight - gy * glyphWidth) < stroke * glyphHeight;
                if ((vertical && (gy >= 0 || gx < stroke)) || bar || diagonal)
                {
                    ink[y * width + x] = true;
                }
            }
        }
    }

    /// <summary>Fractal value noise in 0..1.</summary>
    private static float Fbm(float x, float y, uint seed, int octaves)
    {
        var sum = 0f;
        var amplitude = 0.5f;
        var total = 0f;
        for (var o = 0; o < octaves; o++)
        {
            sum += amplitude * ValueNoise(x, y, seed + (uint)o * 1013u);
            total += amplitude;
            x *= 2;
            y *= 2;
            amplitude *= 0.5f;
        }

        return sum / total;
    }

    private static float ValueNoise(float x, float y, uint seed)
    {
        var xi = (int)MathF.Floor(x);
        var yi = (int)MathF.Floor(y);
        var fx = x - xi;
        var fy = y - yi;
        var sx = fx * fx * (3 - 2 * fx);
        var sy = fy * fy * (3 - 2 * fy);
        var a = Lattice(xi, yi, seed);
        var b = Lattice(xi + 1, yi, seed);
        var c = Lattice(xi, yi + 1, seed);
        var d = Lattice(xi + 1, yi + 1, seed);
        var top = a + (b - a) * sx;
        var bottom = c + (d - c) * sx;
        return top + (bottom - top) * sy;
    }

    private static float Lattice(int x, int y, uint seed) => (Hash((uint)x, (uint)y, seed) >> 8) / 16777216f;

    private static float Grain(uint seed, int x, int y, int channel) =>
        ((Hash((uint)x, (uint)y, seed * 4 + (uint)channel + 99) >> 8) / 16777216f - 0.5f) * (5f / 255f);

    private static uint Hash(uint x, uint y, uint seed)
    {
        var h = seed ^ (x * 0x9E3779B1u) ^ (y * 0x85EBCA77u);
        h ^= h >> 15;
        h *= 0x2C1B3C6Du;
        h ^= h >> 12;
        h *= 0x297A2D39u;
        h ^= h >> 15;
        return h;
    }

    private static float Wrap(float value) => value - MathF.Floor(value);

    private static float Clamp01(float value) => value < 0 ? 0 : value > 1 ? 1 : value;

    /// <summary>A small deterministic generator; <see cref="Random"/> makes no promise across versions.</summary>
    private sealed class Rng(uint seed)
    {
        private uint _state = seed == 0 ? 0x6D2B79F5u : seed;

        public uint NextUInt()
        {
            _state ^= _state << 13;
            _state ^= _state >> 17;
            _state ^= _state << 5;
            return _state;
        }

        public int Next(int exclusiveMax) => (int)(NextUInt() % (uint)exclusiveMax);

        public float NextFloat() => (NextUInt() >> 8) / 16777216f;
    }
}
