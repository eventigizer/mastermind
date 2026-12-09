using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;

namespace Mastermind;

/// <summary>
/// A rounded clip at an element's own size — its ActualWidth and ActualHeight in, a frozen rounded rectangle out — since
/// a Border's corner radius rounds what the Border draws, never what its children draw. Public: the layout probe loads
/// the card template as loose XAML.
/// </summary>
public sealed class RoundedClip : IMultiValueConverter
{
    public double Radius { get; set; }

    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        Geometry clip = Geometry.Empty;
        if (values.Length == 2 && values[0] is double w && values[1] is double h && w > 0 && h > 0)
        {
            clip = new RectangleGeometry(new Rect(0, 0, w, h), Radius, Radius);
            clip.Freeze();
        }
        return clip;
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
