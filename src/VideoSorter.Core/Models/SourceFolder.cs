namespace VideoSorter.Core.Models;

// Implements spec §3: Data Model - SourceFolders table entity
public class SourceFolder
{
    public long Id { get; set; }
    public string Path { get; set; } = string.Empty;
    public string AddedDate { get; set; } = string.Empty;
}
