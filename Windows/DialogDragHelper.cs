using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace Kronix.Windows;

internal static class DialogDragHelper
{
    /// <summary>
    /// Allows dragging a borderless dialog window unless the pointer event originated on an interactive control.
    /// </summary>
    public static void HandleMouseLeftButtonDown(Window window, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left)
        {
            return;
        }

        if (e.OriginalSource is Visual visual)
        {
            DependencyObject? current = visual;
            while (current != null && current != window)
            {
                if (current is ButtonBase or TextBoxBase or DatePicker or ComboBox)
                {
                    return;
                }

                current = VisualTreeHelper.GetParent(current);
            }
        }

        try
        {
            window.DragMove();
        }
        catch (InvalidOperationException)
        {
        }
    }
}
