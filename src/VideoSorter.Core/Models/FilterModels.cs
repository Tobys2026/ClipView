namespace VideoSorter.Core.Models;

// Implements spec §3: Data Model - Duration Buckets Enum for filtering and smart-sort
public enum DurationBucketFilter
{
    All,
    Under30Sec,
    Sec30To60,
    Min1To2,
    Min2To5,
    Min5To10,
    Min10To20,
    Min20To30,
    Min30To60,
    Hr1To2,
    Hr2To3,
    Hr3To5,
    Hr5To10,
    Hr10To15,
    Hr15To20,
    Over20Hr
}

// Implements spec §4.2: Browsing - Resolution Filter Enum
public enum ResolutionFilter
{
    All,
    Res480p,     // height <= 480 or width <= 854
    Res720p,     // height > 480 and height <= 720
    Res1080p,    // height > 720 and height <= 1080
    Res4K        // height > 1080 or width >= 3840
}

// Implements spec §4.2: Browsing - Date Filter Enum
public enum DateFilter
{
    All,
    Today,
    Past7Days,
    Past30Days,
    PastYear
}

// Implements spec §4.2: Browsing - Extensible Query Filter model passed to repository SQL queries
public class VideoQueryFilter
{
    public string? SearchQuery { get; set; }
    public long? SourceFolderId { get; set; }
    // Implements spec §4.2: Filtering media by selected folder or subfolder path
    public string? FolderPathPrefix { get; set; }
    public DurationBucketFilter DurationBucket { get; set; } = DurationBucketFilter.All;
    public ResolutionFilter Resolution { get; set; } = ResolutionFilter.All;
    public DateFilter Date { get; set; } = DateFilter.All;
    // Implements spec §4.7: Tag filtering extends the Phase 6 filter layer
    public long? TagId { get; set; }

    // Implements spec §4.2: Browsing - Value comparison so the collection can skip a re-query when a
    // filter change turns out to be no change. Resetting the combo boxes raises one SelectionChanged
    // per control, and each rebuilt an identical filter that forced a fresh COUNT(*) and a full
    // collection reset.
    public bool IsEquivalentTo(VideoQueryFilter? other)
    {
        if (other is null) return false;

        return string.Equals(SearchQuery ?? string.Empty, other.SearchQuery ?? string.Empty, StringComparison.Ordinal)
            && SourceFolderId == other.SourceFolderId
            && string.Equals(FolderPathPrefix ?? string.Empty, other.FolderPathPrefix ?? string.Empty, StringComparison.OrdinalIgnoreCase)
            && DurationBucket == other.DurationBucket
            && Resolution == other.Resolution
            && Date == other.Date
            && TagId == other.TagId;
    }
}
