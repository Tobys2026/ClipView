using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using VideoSorter.App.ViewModels;

namespace VideoSorter.App.Controls;

// Implements spec §4.1, §4.12, §4.13: Code-behind for ProblemFilesControl
public sealed partial class ProblemFilesControl : UserControl
{
    public static readonly DependencyProperty ViewModelProperty =
        DependencyProperty.Register(
            nameof(ViewModel),
            typeof(MainViewModel),
            typeof(ProblemFilesControl),
            new PropertyMetadata(null));

    public MainViewModel? ViewModel
    {
        get => (MainViewModel?)GetValue(ViewModelProperty);
        set => SetValue(ViewModelProperty, value);
    }

    public ProblemFilesControl()
    {
        InitializeComponent();
    }

    private void RefreshButton_Click(object sender, RoutedEventArgs e)
    {
        ViewModel?.LoadProblemFiles();
    }
}
