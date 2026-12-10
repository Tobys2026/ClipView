using System;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Media;

namespace VideoSorter.App.Converters;

public class IntToBrushConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, string language)
    {
        if (value is int intVal && parameter != null && int.TryParse(parameter.ToString(), out int targetVal))
        {
            if (intVal == targetVal)
            {
                if (Application.Current.Resources.TryGetValue("CardBackgroundFillColorDefaultBrush", out object brush) && brush is Brush b)
                {
                    return b;
                }
                return new SolidColorBrush(Colors.Gray);
            }
        }

        return new SolidColorBrush(Colors.Transparent);
    }

    public object ConvertBack(object value, Type targetType, object parameter, string language)
        => DependencyProperty.UnsetValue;
}
