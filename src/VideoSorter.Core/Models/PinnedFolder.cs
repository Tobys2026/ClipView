namespace VideoSorter.Core.Models;

// Implements spec §4.2: Browsing - Quick-access pinned target folder model
public class PinnedFolder
{
    public long Id { get; set; }
    public string Path { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public int SortOrder { get; set; }
    public string AddedDate { get; set; } = string.Empty;
}
