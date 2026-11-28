using System.Globalization;

namespace Norn.Core.Tasks;

/// <summary>An RGBA color.</summary>
public readonly record struct Rgba(byte R, byte G, byte B, byte A);

/// <summary>Parses a list's Apple <c>calendar-color</c>: <c>#RRGGBB</c> or <c>#RRGGBBAA</c>.</summary>
public static class ListColor
{
    public static Rgba? Parse(string? value)
    {
        if (value is null) return null;
        var hex = value.Trim().TrimStart('#');
        if (hex.Length is not (6 or 8)) return null;
        if (!uint.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var n)) return null;
        if (hex.Length == 6) n = (n << 8) | 0xFF;
        return new Rgba((byte)(n >> 24), (byte)(n >> 16), (byte)(n >> 8), (byte)n);
    }
}
