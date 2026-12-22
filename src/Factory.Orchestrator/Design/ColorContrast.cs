using System.Globalization;

namespace Factory.Orchestrator.Design;

/// <summary>WCAG 2.1 contrast ratio (relative luminance, success criteria 1.4.3 and 1.4.11) for hex colors.</summary>
public static class ColorContrast
{
    /// <summary>What WCAG 2.1 AA asks: 4.5:1 for body text, 3:1 for large text and for UI parts.</summary>
    public static double Required(ContrastUse use) => use == ContrastUse.Text ? 4.5 : 3.0;

    /// <summary>
    /// Contrast ratio between two hex colors, from 1 to 21. A translucent foreground is blended over the background first;
    /// a translucent background is blended over white.
    /// </summary>
    public static double Ratio(string foreground, string background)
    {
        if (!TryParseHex(foreground, out var fg) || !TryParseHex(background, out var bg))
        {
            throw new FormatException($"'{foreground}' or '{background}' is not a hex color.");
        }

        var solidBg = Blend(bg, (1, 1, 1));
        var solidFg = Blend(fg, solidBg);
        var l1 = Luminance(solidFg);
        var l2 = Luminance(solidBg);
        return (Math.Max(l1, l2) + 0.05) / (Math.Min(l1, l2) + 0.05);
    }

    /// <summary>Parses #rgb, #rgba, #rrggbb or #rrggbbaa into 0..1 channels.</summary>
    public static bool TryParseHex(string? text, out (double R, double G, double B, double A) color)
    {
        color = default;
        if (string.IsNullOrEmpty(text) || text[0] != '#' || text.Length is not (4 or 5 or 7 or 9))
        {
            return false;
        }

        var hex = text[1..];
        if (!hex.All(Uri.IsHexDigit))
        {
            return false;
        }

        if (hex.Length <= 4)
        {
            hex = string.Concat(hex.Select(c => $"{c}{c}"));
        }

        double Channel(int index) => int.Parse(hex.AsSpan(index * 2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture) / 255.0;
        color = (Channel(0), Channel(1), Channel(2), hex.Length == 8 ? Channel(3) : 1.0);
        return true;
    }

    private static (double R, double G, double B) Blend((double R, double G, double B, double A) top, (double R, double G, double B) bottom) =>
        (top.R * top.A + bottom.R * (1 - top.A), top.G * top.A + bottom.G * (1 - top.A), top.B * top.A + bottom.B * (1 - top.A));

    private static double Luminance((double R, double G, double B) c) =>
        0.2126 * Linear(c.R) + 0.7152 * Linear(c.G) + 0.0722 * Linear(c.B);

    private static double Linear(double channel) =>
        channel <= 0.04045 ? channel / 12.92 : Math.Pow((channel + 0.055) / 1.055, 2.4);
}
