using System;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Data;

namespace VideoSorter.App.Converters;

/// <summary>
/// Value converter that compares an integer value to a ConverterParameter integer.
/// Returns Visible if they match, Collapsed otherwise.
/// Used for tab content visibility switching.
/// </summary>
public class IntToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, string language)
    {
        if (value is int intVal && parameter != null && int.TryParse(parameter.ToString(), out int targetVal))
        {
            return intVal == targetVal ? Visibility.Visible : Visibility.Collapsed;
        }

        return Visibility.Collapsed;
    }

    public object ConvertBack(object value, Type targetType, object parameter, string language)
        => Microsoft.UI.Xaml.DependencyProperty.UnsetValue;
}
