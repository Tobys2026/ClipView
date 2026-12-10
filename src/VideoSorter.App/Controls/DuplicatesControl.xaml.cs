using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Data;
using VideoSorter.App.ViewModels;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace VideoSorter.App.Controls;

// Value Converters used by DuplicatesControl UI
public class SelectedCountTextConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, string language)
    {
        int count = value is int i ? i : 0;
        return $"{count} item(s) selected";
    }

    public object ConvertBack(object value, Type targetType, object parameter, string language) => DependencyProperty.UnsetValue;
}

public class IntToBoolConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, string language)
    {
        int count = value is int i ? i : 0;
        return count > 0;
    }

    public object ConvertBack(object value, Type targetType, object parameter, string language) => DependencyProperty.UnsetValue;
}

public class ShortHashConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, string language)
    {
        string hash = value is string s ? s : string.Empty;
        if (hash.Length > 16)
        {
            return $"SHA256: {hash[..16]}...";
        }
        return $"SHA256: {hash}";
    }

    public object ConvertBack(object value, Type targetType, object parameter, string language) => DependencyProperty.UnsetValue;
}

public class ItemsCountTextConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, string language)
    {
        int count = value is int i ? i : 0;
        return $"{count} copies";
    }

    public object ConvertBack(object value, Type targetType, object parameter, string language) => DependencyProperty.UnsetValue;
}

public class ReclaimableSpaceTextConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, string language)
    {
        string space = value is string s ? s : string.Empty;
        return $"Reclaimable: {space}";
    }

    public object ConvertBack(object value, Type targetType, object parameter, string language) => DependencyProperty.UnsetValue;
}

// Implements spec §4.8: Duplicate Detection - Code-behind for DuplicatesControl
public sealed partial class DuplicatesControl : UserControl
{
    public static readonly DependencyProperty ViewModelProperty =
        DependencyProperty.Register(
            nameof(ViewModel),
            typeof(DuplicateViewModel),
            typeof(DuplicatesControl),
            new PropertyMetadata(null));

    public DuplicateViewModel? ViewModel
    {
        get => (DuplicateViewModel?)GetValue(ViewModelProperty);
        set => SetValue(ViewModelProperty, value);
    }

    public DuplicatesControl()
    {
        InitializeComponent();
        Resources["SelectedCountTextConverter"] = new SelectedCountTextConverter();
        Resources["IntToBoolConverter"] = new IntToBoolConverter();
        Resources["ShortHashConverter"] = new ShortHashConverter();
        Resources["ItemsCountTextConverter"] = new ItemsCountTextConverter();
        Resources["ReclaimableSpaceTextConverter"] = new ReclaimableSpaceTextConverter();
    }

    private async void DeleteSelectedButton_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel == null) return;
        await ViewModel.DeleteSelectedAsync();
    }

    private async void MoveSelectedButton_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel == null) return;

        var picker = new FolderPicker();
        picker.SuggestedStartLocation = PickerLocationId.ComputerFolder;
        picker.FileTypeFilter.Add("*");

        if (App.CurrentWindow != null)
        {
            var hwnd = WindowNative.GetWindowHandle(App.CurrentWindow);
            InitializeWithWindow.Initialize(picker, hwnd);
        }

        var folder = await picker.PickSingleFolderAsync();
        if (folder != null)
        {
            var selected = ViewModel.DuplicateGroups
                .SelectMany(g => g.Items)
                .Where(i => i.IsSelected)
                .Select(i => (i.Path, (long?)i.Id))
                .ToList();

            if (selected.Count > 0)
            {
                MainPage? mainPage = null;
                if (App.CurrentWindow is MainWindow mainWindow)
                {
                    mainPage = mainWindow.MainPage;
                }
                else if (App.CurrentWindow?.Content is Frame frame && frame.Content is MainPage fmp)
                {
                    mainPage = fmp;
                }
                else if (App.CurrentWindow?.Content is MainPage directMp)
                {
                    mainPage = directMp;
                }

                if (mainPage?.ViewModel != null)
                {
                    await mainPage.ViewModel.ExecuteSortOperationAsync(selected, folder.Path);
                }
            }
        }
    }
}
