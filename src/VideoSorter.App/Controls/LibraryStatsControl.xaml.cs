using Microsoft.UI.Xaml.Controls;
using VideoSorter.Core.Models;

namespace VideoSorter.App.Controls;

// Implements spec §4.9: Library Stats - UserControl displaying aggregate video count, total size, and resolution/format breakdowns
public sealed partial class LibraryStatsControl : UserControl
{
    public LibraryStatsControl()
    {
        this.InitializeComponent();
    }

    // Implements spec §4.9: Populates stats control with aggregate statistics data
    public void Populate(LibraryStats stats)
    {
        if (stats == null) return;

        TotalCountText.Text = stats.TotalVideoCount.ToString("N0");
        TotalSizeText.Text = stats.FormattedTotalSize;

        ResolutionItemsControl.ItemsSource = stats.ResolutionBreakdown;
        CodecItemsControl.ItemsSource = stats.CodecBreakdown;
    }
}
