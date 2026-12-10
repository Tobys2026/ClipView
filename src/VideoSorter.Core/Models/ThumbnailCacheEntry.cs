namespace VideoSorter.Core.Models;

// Implements spec §3: Data Model - ThumbnailCache table entity
public class ThumbnailCacheEntry
{
    public string CacheKey { get; set; } = string.Empty;
    public string FilePath { get; set; } = string.Empty;
    public string LastAccessed { get; set; } = string.Empty;
    public long SizeBytes { get; set; }
}
