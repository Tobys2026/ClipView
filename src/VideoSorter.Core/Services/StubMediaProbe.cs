namespace VideoSorter.Core.Services;

// Implements spec §4.1: Scanning & Indexing - Default Stub Media Probe for Phase 4
public class StubMediaProbe : IMediaProbe
{
    private readonly Func<string, MediaProbeResult>? _customProbeHandler;

    public StubMediaProbe(Func<string, MediaProbeResult>? customProbeHandler = null)
    {
        _customProbeHandler = customProbeHandler;
    }

    // Implements spec §4.1: Scanning & Indexing - Probes media file metadata asynchronously
    public Task<MediaProbeResult> ProbeAsync(string filePath, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (_customProbeHandler != null)
        {
            return Task.FromResult(_customProbeHandler(filePath));
        }

        var fileInfo = new FileInfo(filePath);
        if (!fileInfo.Exists || fileInfo.Length == 0)
        {
            return Task.FromResult(new MediaProbeResult(
                DurationSeconds: null,
                ResolutionWidth: null,
                ResolutionHeight: null,
                Codec: null,
                IsCorrupt: true,
                ErrorMessage: "File is missing or zero-length"
            ));
        }

        // Return mock probe results for valid files in stub mode
        return Task.FromResult(new MediaProbeResult(
            DurationSeconds: 120.0,
            ResolutionWidth: 1920,
            ResolutionHeight: 1080,
            Codec: "h264",
            IsCorrupt: false,
            ErrorMessage: null
        ));
    }
}
