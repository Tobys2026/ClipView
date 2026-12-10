using System;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Data;

namespace VideoSorter.App.Converters;

/// <summary>
/// Returns Visible when the bound integer count is zero (i.e. list is empty),
/// Collapsed otherwise. Used to drive empty-state placeholders.
/// Pass parameter="invert" to reverse: Visible when count > 0.
/// </summary>
public class CountToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, string language)
    {
        bool isEmpty = value is int count && count == 0;
        bool invert = parameter is string s && s.Equals("invert", StringComparison.OrdinalIgnoreCase);
        bool show = invert ? !isEmpty : isEmpty;
        return show ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object value, Type targetType, object parameter, string language)
        => Microsoft.UI.Xaml.DependencyProperty.UnsetValue;
}
