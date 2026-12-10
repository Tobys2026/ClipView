namespace VideoSorter.Core.Models;

// Implements spec §3: Data Model - Tags table entity
public class Tag
{
    public long Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string Color { get; set; } = string.Empty;
    public bool IsPreset { get; set; }
}
