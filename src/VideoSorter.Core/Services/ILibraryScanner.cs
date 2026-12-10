namespace VideoSorter.Core.Services;

// Implements spec §4.1: Scanning & Indexing - Two-Phase Library Scanner Interface
public interface ILibraryScanner
{
    Task<ScanResult> ScanAsync(
        IEnumerable<string> sourceFolderPaths,
        IProgress<ScanProgressReport>? progress = null,
        CancellationToken cancellationToken = default);
}
