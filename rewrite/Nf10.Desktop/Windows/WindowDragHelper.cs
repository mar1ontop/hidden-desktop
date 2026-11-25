using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace Nf10.Desktop;


internal static class WindowDragHelper
{
    public static bool ShouldBeginDrag(MouseButtonEventArgs e)
    {
        return e.ChangedButton == MouseButton.Left
            && (e.OriginalSource is not DependencyObject source || !IsInsideInteractiveControl(source));
    }

    public static bool IsInsideInteractiveControl(DependencyObject source)
    {
        return IsInsideMatch(source, static current => current is ButtonBase);
    }

    public static bool IsInsideInputAwareControl(DependencyObject source)
    {
        return IsInsideMatch(source, static current => current is ButtonBase or TextBoxBase or Selector);
    }

    public static bool IsInsideMatch(DependencyObject source, Func<DependencyObject, bool> isMatch)
    {
        DependencyObject? current = source;
        while (current is not null)
        {
            if (isMatch(current))
            {
                return true;
            }

            try
            {
                current = VisualTreeHelper.GetParent(current);
            }
            catch (InvalidOperationException)
            {
                current = LogicalTreeHelper.GetParent(current);
            }
            catch (ArgumentException)
            {
                current = LogicalTreeHelper.GetParent(current);
            }
        }

        return false;
    }
}
