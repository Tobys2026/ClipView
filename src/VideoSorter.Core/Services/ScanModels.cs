using VideoSorter.Core.Models;

namespace VideoSorter.Core.Services;

// Implements spec §4.1: Scanning & Indexing - Scanner phase enum
public enum ScanPhase
{
    Phase1_FilesystemScan,
    Phase2_MediaProbe
}

// Implements spec §4.1: Scanning & Indexing - Permission denied error details
public record PermissionDeniedError(string Path, string Reason);

// Implements spec §4.1: Scanning & Indexing - Scan progress report
public class ScanProgressReport
{
    public ScanPhase Phase { get; set; }
    public int TotalFilesDiscovered { get; set; }
    public int FilesProcessed { get; set; }
    public string? CurrentFilePath { get; set; }

    // The videos probed since the previous report. Batched rather than one report per file: every
    // report is marshalled onto the dispatcher, and the phase-2 pass used to raise one per probed
    // video, which queued UI work faster than the UI thread could drain it. Spec §4.1, §6.
    public IReadOnlyList<Video> ProbedVideos { get; set; } = Array.Empty<Video>();
    public IReadOnlyList<PermissionDeniedError> PermissionDeniedErrors { get; set; } = Array.Empty<PermissionDeniedError>();
}

// Implements spec §4.1: Scanning & Indexing - Final scan result summary
public class ScanResult
{
    public int DiscoveredCount { get; set; }
    public int PermissionDeniedCount { get; set; }
    public int CorruptCount { get; set; }
    public TimeSpan Phase1Duration { get; set; }
    public TimeSpan Phase2Duration { get; set; }
    public IReadOnlyList<PermissionDeniedError> PermissionDeniedErrors { get; set; } = Array.Empty<PermissionDeniedError>();
}
