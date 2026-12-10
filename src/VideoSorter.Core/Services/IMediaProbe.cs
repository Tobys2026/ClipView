namespace VideoSorter.Core.Services;

// Implements spec §4.1: Scanning & Indexing - Media Probe Result DTO
public record MediaProbeResult(
    double? DurationSeconds,
    int? ResolutionWidth,
    int? ResolutionHeight,
    string? Codec,
    bool IsCorrupt,
    string? ErrorMessage = null,
    string? ThumbnailPath = null,
    string? ScrubStripPath = null
);

// Implements spec §4.1: Scanning & Indexing - Media Probe Interface (to be implemented via FFmpeg in Phase 7)
public interface IMediaProbe
{
    Task<MediaProbeResult> ProbeAsync(string filePath, CancellationToken cancellationToken = default);
}
