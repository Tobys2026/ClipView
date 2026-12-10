using System;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Data;

namespace VideoSorter.App;

// Implements spec §4.2: Browsing - Value converter converting boolean to Visibility.
// Pass ConverterParameter="invert" to reverse: Visible when false, Collapsed when true.
public class BoolToVisibilityConverter : IValueConverter
{
    // Implements spec §4.2: Browsing - Converts bool to Visibility.Visible / Visibility.Collapsed.
    // Supports ConverterParameter="invert" to flip the result.
    public object Convert(object value, Type targetType, object parameter, string language)
    {
        bool flag = value is bool b && b;
        bool invert = parameter is string s && s.Equals("invert", StringComparison.OrdinalIgnoreCase);
        bool show = invert ? !flag : flag;
        return show ? Visibility.Visible : Visibility.Collapsed;
    }

    // Implements spec §4.2: Browsing - Converts Visibility to bool
    public object ConvertBack(object value, Type targetType, object parameter, string language)
    {
        return value is Visibility v && v == Visibility.Visible;
    }
}
