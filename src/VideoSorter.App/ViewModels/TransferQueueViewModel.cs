using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using VideoSorter.Core.Services;

namespace VideoSorter.App.ViewModels;

// Implements spec §4.4: Transfer Queue - ViewModel for transfer progress overlay and cancellation
public partial class TransferQueueViewModel : ObservableObject
{
    [ObservableProperty]
    public partial bool IsVisible { get; set; }

    [ObservableProperty]
    public partial string CurrentFileName { get; set; } = string.Empty;

    [ObservableProperty]
    public partial double OverallProgressPercent { get; set; }

    [ObservableProperty]
    public partial double CurrentFileProgressPercent { get; set; }

    [ObservableProperty]
    public partial string StatusText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsCrossVolume { get; set; }

    private CancellationTokenSource? _cts;

    public IProgress<TransferProgressReport> Progress { get; }

    public TransferQueueViewModel()
    {
        Progress = new Progress<TransferProgressReport>(ReportProgress);
    }

    public CancellationToken StartNewTransfer()
    {
        _cts?.Cancel();
        _cts?.Dispose();
        _cts = new CancellationTokenSource();

        IsVisible = true;
        OverallProgressPercent = 0;
        CurrentFileProgressPercent = 0;
        StatusText = "Preparing transfer...";
        CurrentFileName = string.Empty;

        return _cts.Token;
    }

    private void ReportProgress(TransferProgressReport report)
    {
        if (report.IsCompleted || report.IsCancelled)
        {
            IsVisible = false;
            return;
        }

        IsVisible = true;
        CurrentFileName = report.CurrentFileName;
        OverallProgressPercent = report.OverallProgressPercent;
        CurrentFileProgressPercent = report.CurrentFileProgressPercent;
        IsCrossVolume = report.IsCrossVolume;

        double overallMbTransferred = report.OverallBytesTransferred / (1024.0 * 1024.0);
        double overallMbTotal = report.OverallTotalBytes / (1024.0 * 1024.0);

        if (report.OverallTotalBytes > 0)
        {
            StatusText = $"Transferring {report.CurrentItemIndex} of {report.TotalItemsCount} ({overallMbTransferred:F1} MB / {overallMbTotal:F1} MB)";
        }
        else
        {
            StatusText = $"Transferring item {report.CurrentItemIndex} of {report.TotalItemsCount}";
        }
    }

    [RelayCommand]
    // Implements spec §4.4: Transfer Queue - Cancels current active file transfer
    public void Cancel()
    {
        _cts?.Cancel();
        StatusText = "Cancelling transfer...";
    }
}
