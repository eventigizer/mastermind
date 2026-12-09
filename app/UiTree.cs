using System.Windows;
using System.Windows.Media;

namespace Mastermind;

/// <summary>Walking up the WPF tree.</summary>
internal static class UiTree
{
    /// <summary>The element's parent: the visual one — a control's template parts live only in the visual tree — else,
    /// for a non-visual source such as a text <c>Run</c>, the logical one.</summary>
    public static DependencyObject Parent(DependencyObject d) => d is Visual or System.Windows.Media.Media3D.Visual3D
        ? VisualTreeHelper.GetParent(d)
        : LogicalTreeHelper.GetParent(d);
}
