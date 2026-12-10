using System;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Data;

namespace VideoSorter.App;

// Implements spec §4.2: Browsing - Value converter for boolean negation
public class InverseBoolConverter : IValueConverter
{
    // Implements spec §4.2: Browsing - Inverts a boolean, coercing to the binding target type.
    // x:Bind casts a converter's return value straight to the target type, so a Visibility
    // target must be handed a Visibility rather than a bool.
    public object Convert(object value, Type targetType, object parameter, string language)
    {
        bool inverted = value is bool b ? !b : true;

        if (targetType == typeof(Visibility))
        {
            return inverted ? Visibility.Visible : Visibility.Collapsed;
        }

        return inverted;
    }

    // Implements spec §4.2: Browsing - Inverts back to a boolean source value from bool or Visibility
    public object ConvertBack(object value, Type targetType, object parameter, string language)
    {
        bool current = value switch
        {
            bool b => b,
            Visibility v => v == Visibility.Visible,
            _ => false
        };

        return !current;
    }
}
