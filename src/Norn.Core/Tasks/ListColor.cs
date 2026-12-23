using System.Globalization;
using System.Runtime.InteropServices;

namespace Norn.Core.Tasks;

/// <summary>An RGBA color.</summary>
[StructLayout(LayoutKind.Auto)]
public readonly record struct Rgba(byte R, byte G, byte B, byte A);

/// <summary>Parses a list's Apple <c>calendar-color</c>: <c>#RRGGBB</c> or <c>#RRGGBBAA</c>.</summary>
public static class ListColor
{
    public static Rgba? Parse(string? value)
    {
        if (value is null) return null;
        string hex = value.Trim().TrimStart('#');
        if (hex.Length is not (6 or 8)) return null;
        if (!uint.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint n)) return null;
        if (hex.Length == 6) n = (n << 8) | 0xFF;
        return new Rgba((byte)(n >> 24), (byte)(n >> 16), (byte)(n >> 8), (byte)n);
    }

    /// <summary>The WCAG contrast ratio that body text needs (AA).</summary>
    public const double ReadableContrast = 4.5;

    /// <summary>
    /// <paramref name="color"/> as text on <paramref name="background"/>: unchanged if it already has
    /// <see cref="ReadableContrast"/>, otherwise blended toward white (on a dark background) or black
    /// (on a light one) just far enough to reach it, so the hue stays recognizable.
    /// </summary>
    public static Rgba ReadableOn(Rgba color, Rgba background)
    {
        Rgba opaque = color with { A = 255 };
        if (Contrast(opaque, background) >= ReadableContrast) return opaque;
        Rgba target = Luminance(background) < 0.5 ? new Rgba(255, 255, 255, 255) : new Rgba(0, 0, 0, 255);
        for (int step = 1; step <= 20; step++)
        {
            Rgba mixed = Mix(opaque, target, step / 20.0);
            if (Contrast(mixed, background) >= ReadableContrast) return mixed;
        }
        return target;
    }

    /// <summary>Black or white, whichever is easier to read on <paramref name="fill"/>.</summary>
    public static Rgba TextOn(Rgba fill)
    {
        Rgba black = new(0, 0, 0, 255), white = new(255, 255, 255, 255);
        return Contrast(white, fill) >= Contrast(black, fill) ? white : black;
    }

    /// <summary>WCAG contrast ratio between two colors (1 to 21).</summary>
    public static double Contrast(Rgba a, Rgba b)
    {
        (double la, double lb) = (Luminance(a), Luminance(b));
        return (Math.Max(la, lb) + 0.05) / (Math.Min(la, lb) + 0.05);
    }

    /// <summary>WCAG relative luminance (0 black to 1 white).</summary>
    public static double Luminance(Rgba c)
    {
        static double Channel(byte v)
        {
            double s = v / 255.0;
            return s <= 0.04045 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
        }
        return 0.2126 * Channel(c.R) + 0.7152 * Channel(c.G) + 0.0722 * Channel(c.B);
    }

    private static Rgba Mix(Rgba from, Rgba to, double amount) => new(
        (byte)Math.Round(from.R + (to.R - from.R) * amount),
        (byte)Math.Round(from.G + (to.G - from.G) * amount),
        (byte)Math.Round(from.B + (to.B - from.B) * amount),
        255);
}
