using Microsoft.UI.Xaml.Controls;
using VideoSorter.App.ViewModels;

namespace VideoSorter.App.Controls;

// Implements spec §4.4: Transfer Queue - UserControl for visible transfer queue UI
public sealed partial class TransferQueueControl : UserControl
{
    public TransferQueueViewModel ViewModel { get; } = new();

    public TransferQueueControl()
    {
        this.InitializeComponent();
    }
}
