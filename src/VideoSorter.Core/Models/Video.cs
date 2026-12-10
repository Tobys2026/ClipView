namespace VideoSorter.Core.Models;

// Implements spec §3: Data Model - Videos table entity
public class Video
{
    public long Id { get; set; }
    public string Path { get; set; } = string.Empty;
    public string Filename { get; set; } = string.Empty;
    public long SizeBytes { get; set; }
    public string DateModified { get; set; } = string.Empty;
    public string DateCreated { get; set; } = string.Empty;
    public double? DurationSeconds { get; set; }
    public int? ResolutionWidth { get; set; }
    public int? ResolutionHeight { get; set; }
    public string? Codec { get; set; }
    public string? HashPartial { get; set; }
    public string? HashFull { get; set; }
    public string Status { get; set; } = VideoStatus.PendingProbe;
    public long SourceFolderId { get; set; }
}
