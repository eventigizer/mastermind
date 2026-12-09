using Brush = System.Windows.Media.Brush;
using Color = System.Windows.Media.Color;

namespace Mastermind;

/// <summary>
/// The glow colours a card's menu offers — none a status hue (App.xaml's Amber, Green, Blue, Red, the busy grey) and no
/// terracotta, Claude's brand colour — and the brush each glow's stroke draws with. Public: the layout probe renders a
/// card in each.
/// </summary>
public static class CardPalette
{
    public static readonly IReadOnlyList<(string Name, Color Color)> Colours = new[]
    {
        ("Violet", Color.FromRgb(0xA7, 0x8B, 0xFA)),
        ("Pink",   Color.FromRgb(0xF4, 0x72, 0xB6)),
        ("Teal",   Color.FromRgb(0x2D, 0xD4, 0xBF)),
        ("Pearl",  Color.FromRgb(0xE7, 0xE5, 0xE4)),
    };

    private static readonly Dictionary<string, Brush> Strokes = Colours.ToDictionary(c => c.Name, c => (Brush)Paint.Solid(c.Color));

    /// <summary>The glow's stroke for a palette name; null for none, or a name the palette no longer holds.</summary>
    public static Brush? GlowBrush(string? name) => name != null && Strokes.TryGetValue(name, out var b) ? b : null;
}
