using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace Kronix.Windows;

public partial class ExportOptionsWindow : Window
{
    public bool IsXlsx => XlsxRadioButton.IsChecked == true;
    public bool SeparateCustomers => SeparateCustomersCheckBox.IsChecked == true;
    public bool IncludeSummary => IncludeSummaryCheckBox.IsChecked == true;
    public bool UseDecimalHours => DecimalHoursRadioButton.IsChecked == true;
    public bool MarkExportedAsBilled => MarkExportedAsBilledCheckBox.IsChecked == true;
    public bool IncludeHourlyRate => IncludeHourlyRateCheckBox.IsChecked == true;

    public ExportOptionsWindow()
    {
        InitializeComponent();
    }

    private void ContinueButton_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = true;
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
    }

    private void Window_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left)
        {
            if (e.OriginalSource is Visual visual)
            {
                DependencyObject? current = visual;
                while (current != null && current != this)
                {
                    if (current is System.Windows.Controls.Primitives.ButtonBase ||
                        current is CheckBox ||
                        current is RadioButton)
                    {
                        return;
                    }

                    current = VisualTreeHelper.GetParent(current);
                }
            }

            try
            {
                DragMove();
            }
            catch (InvalidOperationException)
            {
            }
        }
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Key is Key.Enter or Key.Escape)
        {
            DialogResult = e.Key == Key.Enter;
            e.Handled = true;
            return;
        }

        base.OnKeyDown(e);
    }
}
