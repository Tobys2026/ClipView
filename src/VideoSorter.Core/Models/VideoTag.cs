namespace VideoSorter.Core.Models;

// Implements spec §3: Data Model - VideoTags join table entity
public class VideoTag
{
    public long VideoId { get; set; }
    public long TagId { get; set; }
}
