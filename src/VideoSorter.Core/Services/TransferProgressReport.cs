namespace VideoSorter.Core.Services;

// Implements spec §4.4: Transfer Queue - Progress report data model for file transfers
public class TransferProgressReport
{
    public int CurrentItemIndex { get; set; }
    public int TotalItemsCount { get; set; }
    public string CurrentFileName { get; set; } = string.Empty;
    public string SourcePath { get; set; } = string.Empty;
    public string DestPath { get; set; } = string.Empty;
    public long CurrentFileBytesTransferred { get; set; }
    public long CurrentFileTotalBytes { get; set; }
    public long OverallBytesTransferred { get; set; }
    public long OverallTotalBytes { get; set; }
    public bool IsCrossVolume { get; set; }
    public bool IsCompleted { get; set; }
    public bool IsCancelled { get; set; }

    public double CurrentFileProgressPercent => CurrentFileTotalBytes > 0
        ? Math.Clamp((double)CurrentFileBytesTransferred / CurrentFileTotalBytes * 100.0, 0, 100)
        : 100.0;

    public double OverallProgressPercent => OverallTotalBytes > 0
        ? Math.Clamp((double)OverallBytesTransferred / OverallTotalBytes * 100.0, 0, 100)
        : (TotalItemsCount > 0 ? Math.Clamp((double)CurrentItemIndex / TotalItemsCount * 100.0, 0, 100) : 100.0);

    // Implements spec §4.4: Transfer Queue - Takes a point-in-time copy for handing to IProgress.
    // The live report object is mutated by the copy loop on a background thread; publishing it
    // directly lets the UI read half-updated byte counts.
    public TransferProgressReport Snapshot() => new()
    {
        CurrentItemIndex = CurrentItemIndex,
        TotalItemsCount = TotalItemsCount,
        CurrentFileName = CurrentFileName,
        SourcePath = SourcePath,
        DestPath = DestPath,
        CurrentFileBytesTransferred = CurrentFileBytesTransferred,
        CurrentFileTotalBytes = CurrentFileTotalBytes,
        OverallBytesTransferred = OverallBytesTransferred,
        OverallTotalBytes = OverallTotalBytes,
        IsCrossVolume = IsCrossVolume,
        IsCompleted = IsCompleted,
        IsCancelled = IsCancelled
    };
}
