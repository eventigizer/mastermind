using Color = System.Windows.Media.Color;
using ColorConverter = System.Windows.Media.ColorConverter;
using SolidColorBrush = System.Windows.Media.SolidColorBrush;

namespace Mastermind;

/// <summary>The colours code paints with.</summary>
internal static class Paint
{
    /// <summary>A brush of a <c>#RRGGBB</c> or <c>#AARRGGBB</c> colour, frozen so any thread may read it.</summary>
    public static SolidColorBrush Solid(string hex) => Solid((Color)ColorConverter.ConvertFromString(hex));

    /// <summary>A brush of the colour, frozen so any thread may read it.</summary>
    public static SolidColorBrush Solid(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }
}
