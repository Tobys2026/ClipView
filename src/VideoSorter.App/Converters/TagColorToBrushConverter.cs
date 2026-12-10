using System;
using Microsoft.UI;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Media;

namespace VideoSorter.App.Converters;

// Implements spec §4.7: Converts tag hex color string (e.g., "#FF3B30") to WinUI SolidColorBrush
public class TagColorToBrushConverter : IValueConverter
{
    // Tag colors are a small fixed set, but this converter runs once per tag badge per container
    // realization - so an uncached version re-parsed the same hex and allocated a fresh brush on
    // every tile that scrolled into view. Brushes are shared freely in WinUI, so one instance per
    // distinct color is enough. Binding evaluation is UI-thread only, hence the plain Dictionary.
    private static readonly Dictionary<string, SolidColorBrush> BrushCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly SolidColorBrush FallbackBrush = new(Colors.Gray);

    // The Add/Edit Tag picker offers these palette entries by name, so a tag created through Settings
    // stores "Red" rather than a hex triple. Parsing hex alone rendered every one of them as the grey
    // fallback - including the picker's own default selection. Values match 004_SeedPresetTags.sql so
    // a named tag and the seeded preset of the same name are the same colour.
    private static readonly Dictionary<string, string> PresetNameToHex = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Red"] = "FF3B30",
        ["Orange"] = "FF9500",
        ["Yellow"] = "FFCC00",
        ["Green"] = "34C759",
        ["Blue"] = "007AFF",
        ["Purple"] = "AF52DE",
        ["Gray"] = "8E8E93",
        ["Grey"] = "8E8E93"
    };

    public object Convert(object value, Type targetType, object parameter, string language)
    {
        if (value is string hex && !string.IsNullOrWhiteSpace(hex))
        {
            if (BrushCache.TryGetValue(hex, out var cached))
            {
                return cached;
            }

            string originalHex = hex;
            try
            {
                string trimmed = hex.TrimStart('#');
                if (PresetNameToHex.TryGetValue(trimmed, out var mappedHex))
                {
                    trimmed = mappedHex;
                }

                SolidColorBrush? parsed = null;

                if (trimmed.Length == 6)
                {
                    byte r = System.Convert.ToByte(trimmed.Substring(0, 2), 16);
                    byte g = System.Convert.ToByte(trimmed.Substring(2, 2), 16);
                    byte b = System.Convert.ToByte(trimmed.Substring(4, 2), 16);
                    parsed = new SolidColorBrush(ColorHelper.FromArgb(255, r, g, b));
                }
                else if (trimmed.Length == 8)
                {
                    byte a = System.Convert.ToByte(trimmed.Substring(0, 2), 16);
                    byte r = System.Convert.ToByte(trimmed.Substring(2, 2), 16);
                    byte g = System.Convert.ToByte(trimmed.Substring(4, 2), 16);
                    byte b = System.Convert.ToByte(trimmed.Substring(6, 2), 16);
                    parsed = new SolidColorBrush(ColorHelper.FromArgb(a, r, g, b));
                }

                if (parsed != null)
                {
                    BrushCache[originalHex] = parsed;
                    return parsed;
                }
            }
            catch
            {
                // Fallback to default gray
            }

            // Cache the miss too: a malformed color would otherwise re-parse and re-throw on every
            // realization of every tile carrying that tag.
            BrushCache[originalHex] = FallbackBrush;
        }
        return FallbackBrush;
    }

    public object ConvertBack(object value, Type targetType, object parameter, string language)
    {
        return Microsoft.UI.Xaml.DependencyProperty.UnsetValue;
    }
}
