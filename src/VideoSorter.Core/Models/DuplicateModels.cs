namespace VideoSorter.Core.Models;

// Implements spec §4.8: Duplicate Detection - Data models for duplicate groups, scan progress, and scan results
public class DuplicateGroup
{
    public string FullHash { get; set; } = string.Empty;
    public long SizeBytes { get; set; }
    public List<Video> Videos { get; set; } = new();

    public int DuplicateCount => Videos.Count > 1 ? Videos.Count - 1 : 0;
    public long ReclaimableBytes => DuplicateCount * SizeBytes;
}

public class DuplicateScanProgress
{
    public int CurrentStage { get; set; } // 1: Size, 2: Partial Hash, 3: Full Hash, 4: Complete
    public int TotalFiles { get; set; }
    public int ProcessedFiles { get; set; }
    public int Stage1SizeCandidates { get; set; }
    public int Stage2PartialHashCandidates { get; set; }
    public int Stage3FullHashCandidates { get; set; }
    public int DuplicateGroupsFound { get; set; }
    public int TotalDuplicateFilesCount { get; set; }
    public long TotalReclaimableBytes { get; set; }
    public string StatusText { get; set; } = string.Empty;
}

public class DuplicateScanResult
{
    public List<DuplicateGroup> DuplicateGroups { get; set; } = new();
    public int TotalFilesScanned { get; set; }
    public int Stage1SizeCandidates { get; set; }
    public int Stage2PartialHashCandidates { get; set; }
    public int Stage3FullHashCandidates { get; set; }
    public long TotalReclaimableBytes { get; set; }

    public int TotalDuplicateFilesCount => DuplicateGroups.Sum(g => g.DuplicateCount);
}
