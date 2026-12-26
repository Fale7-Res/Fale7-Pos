namespace Falah.Client.Design;

/// <summary>One picture of paper-cut layers. Tops are fractions of the height, one per colour, top to bottom.</summary>
public sealed record LayerPlan(IReadOnlyList<uint> Colors, IReadOnlyList<double> Tops, string Seed, uint? Sky, bool LastIsFlat,
    bool Sesame, double Wave, double Shadow = 0.30);

/// <summary>
/// Paints the layers into plain pixels (BGRA, premultiplied). A picture is painted once per item and size and then reused,
/// so a menu of forty cards costs the till forty small images, not hundreds of live shapes. No WinUI here: it is tested
/// without a window.
/// </summary>
public static class LayerPainter
{
    public static byte[] Paint(int width, int height, double scale, LayerPlan plan)
    {
        if (width <= 0 || height <= 0) return Array.Empty<byte>();
        var px = new float[width * height * 4];
        if (plan.Sky is { } sky)
            for (var i = 0; i < px.Length; i += 4) { px[i] = sky & 255; px[i + 1] = sky >> 8 & 255; px[i + 2] = sky >> 16 & 255; px[i + 3] = 1; }

        var random = new Random(IngredientPalette.Hash(plan.Seed));
        var soft = Math.Max(1.5, 7 * scale);
        for (var n = 0; n < plan.Colors.Count; n++)
        {
            var flat = plan.LastIsFlat && n == plan.Colors.Count - 1;
            var edge = Edge(width, height * plan.Tops[n], plan.Wave * height * (flat ? 0.6 : 1), random);
            PaintLayer(px, width, height, edge, plan.Colors[n], flat, soft, n == 0 && plan.Sky is null ? plan.Shadow * 0.5 : plan.Shadow, scale);
            if (n == 0 && plan.Sesame) PaintSesame(px, width, height, edge, height * (plan.Tops.Count > 1 ? plan.Tops[1] - plan.Tops[0] : 0.2), scale, random);
        }

        var bytes = new byte[px.Length];
        for (var i = 0; i < px.Length; i += 4)
        {
            var a = px[i + 3];
            bytes[i] = (byte)Math.Clamp(px[i] * a + .5f, 0, 255); bytes[i + 1] = (byte)Math.Clamp(px[i + 1] * a + .5f, 0, 255);
            bytes[i + 2] = (byte)Math.Clamp(px[i + 2] * a + .5f, 0, 255); bytes[i + 3] = (byte)Math.Clamp(a * 255 + .5f, 0, 255);
        }
        return bytes;
    }

    private static double[] Edge(int width, double top, double wave, Random random)
    {
        double p1 = random.NextDouble() * 6.283, p2 = random.NextDouble() * 6.283,
            f1 = 0.7 + random.NextDouble() * 0.55, f2 = 1.7 + random.NextDouble() * 0.9;
        var edge = new double[width];
        for (var x = 0; x < width; x++)
        {
            var t = 6.283 * x / width;
            edge[x] = top + wave * (0.72 * Math.Sin(p1 + f1 * t) + 0.28 * Math.Sin(p2 + f2 * t));
        }
        return edge;
    }

    private static void PaintLayer(float[] px, int width, int height, double[] edge, uint color, bool flat, double soft, double shadow, double scale)
    {
        // At least a pixel each way, and wholly inside the layer: the light runs along the edge without breaking into dashes.
        var rimHalf = Math.Max(1, 0.9 * scale);
        float r = color >> 16 & 255, g = color >> 8 & 255, b = color & 255;
        for (var x = 0; x < width; x++)
        {
            var top = edge[x];
            // The layer's soft shadow on whatever is behind it.
            for (var y = Math.Max(0, (int)(top - soft * 2.4)); y < Math.Min(height, (int)Math.Ceiling(top)); y++)
            {
                var d = (top - y) / soft;
                Blend(px, (y * width + x) * 4, 42, 20, 0, (float)(shadow * Math.Exp(-d * d)));
            }
            for (var y = Math.Max(0, (int)Math.Floor(top - 0.5)); y < height; y++)
            {
                var cover = (float)Math.Clamp(y + 1 - top, 0, 1);
                if (cover <= 0) continue;
                float lr = r, lg = g, lb = b;
                if (!flat)
                {
                    // Light from the top corner: a touch of white fading into a touch of brown.
                    var t = ((float)x / width + (float)y / height) / 2;
                    var light = 0.16f * (1 - t); var dark = 0.12f * t;
                    lr = (lr + (255 - lr) * light) * (1 - dark) + 42 * dark; lg = (lg + (255 - lg) * light) * (1 - dark) + 15 * dark; lb = (lb + (255 - lb) * light) * (1 - dark);
                    var rim = (float)(1 - Math.Abs(y - top - rimHalf) / rimHalf);
                    if (rim > 0) { rim *= 0.42f; lr += (255 - lr) * rim; lg += (255 - lg) * rim; lb += (255 - lb) * rim; }
                }
                Blend(px, (y * width + x) * 4, lb, lg, lr, cover, rgbOrder: false);
            }
        }
    }

    private static void PaintSesame(float[] px, int width, int height, double[] edge, double depth, double scale, Random random)
    {
        double rx = 3.4 * scale, ry = 2.0 * scale;
        for (var i = 0; i < (int)(width / scale / 20); i++)
        {
            var cx = 8 * scale + random.NextDouble() * Math.Max(1, width - 16 * scale);
            var cy = edge[Math.Clamp((int)cx, 0, width - 1)] + 6 * scale + random.NextDouble() * Math.Max(2 * scale, depth * 0.62 - 6 * scale);
            var angle = (random.NextDouble() - .5) * 1.4; double cos = Math.Cos(angle), sin = Math.Sin(angle);
            for (var y = Math.Max(0, (int)(cy - rx - 1)); y <= Math.Min(height - 1, (int)(cy + rx + 1)); y++)
                for (var x = Math.Max(0, (int)(cx - rx - 1)); x <= Math.Min(width - 1, (int)(cx + rx + 1)); x++)
                {
                    double dx = x + .5 - cx, dy = y + .5 - cy, u = (dx * cos + dy * sin) / rx, v = (-dx * sin + dy * cos) / ry;
                    var cover = Math.Clamp((1 - Math.Sqrt(u * u + v * v)) * ry + .5, 0, 1);
                    if (cover > 0) Blend(px, (y * width + x) * 4, 0xCC, 0xF0, 0xFF, (float)(cover * .9), rgbOrder: false);
                }
        }
    }

    /// <summary>Source-over in straight colour. The channels are R, G, B, or B, G, R when rgbOrder is false.</summary>
    private static void Blend(float[] px, int i, float c0, float c1, float c2, float alpha, bool rgbOrder = true)
    {
        var (b, g, r) = rgbOrder ? (c2, c1, c0) : (c0, c1, c2);
        var under = px[i + 3]; var a = alpha + under * (1 - alpha);
        if (a <= 0) return;
        var k = under * (1 - alpha);
        px[i] = (b * alpha + px[i] * k) / a; px[i + 1] = (g * alpha + px[i + 1] * k) / a; px[i + 2] = (r * alpha + px[i + 2] * k) / a; px[i + 3] = a;
    }
}
