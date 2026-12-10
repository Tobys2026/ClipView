using System;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Data;

namespace VideoSorter.App.Converters;

/// <summary>
/// Returns true when the bound integer equals the ConverterParameter integer. Spec §4.2.
/// </summary>
/// <remarks>
/// Drives the checked state of segmented <c>ToggleButton</c> tabs whose selection is stored as an
/// index. The left rail previously drove tab selection by converting the same index straight to a
/// <c>Background</c> brush, which bypassed the control's own checked/hover/pressed visual states and
/// left the active tab almost indistinguishable from the inactive one.
/// </remarks>
public class IntEqualsToBoolConverter : IValueConverter
{
    /// <summary>Compares the bound index to the parameter. Spec §4.2.</summary>
    public object Convert(object value, Type targetType, object parameter, string language)
    {
        if (value is int intVal && parameter != null && int.TryParse(parameter.ToString(), out int targetVal))
        {
            return intVal == targetVal;
        }

        return false;
    }

    /// <summary>Not used: selection is written by the tab click handlers, not by the toggle. Spec §4.2.</summary>
    public object ConvertBack(object value, Type targetType, object parameter, string language)
        => DependencyProperty.UnsetValue;
}
