namespace VideoSorter.Core.Models;

// Implements spec §3: Data Model - ScrubStrips table entity
public class ScrubStripEntry
{
    public string CacheKey { get; set; } = string.Empty;
    public string FilePath { get; set; } = string.Empty;
    public int FrameCount { get; set; }
    public string LastAccessed { get; set; } = string.Empty;
    public long SizeBytes { get; set; }
}
