namespace VideoSorter.Core.Services;

/// <summary>
/// Read-only container metadata beyond what the library indexes, gathered on demand for the video
/// info dialog. Spec §4.2.
/// </summary>
/// <remarks>
/// Deliberately separate from <see cref="MediaProbeResult"/> and not persisted. None of these fields
/// are searchable, sortable or filterable, so putting them in the Videos table would mean a
/// migration plus a full re-probe of an existing library to backfill rows - for data that is only
/// ever read one file at a time, while a dialog is open.
/// </remarks>
/// <param name="BitrateBitsPerSecond">Container-level bitrate, or null when the container omits it.</param>
/// <param name="FrameRate">Average frames per second of the video stream.</param>
/// <param name="ContainerFormat">Human-readable container name, e.g. "QuickTime / MOV".</param>
/// <param name="PixelFormat">Pixel format of the video stream, e.g. "yuv420p".</param>
/// <param name="CreationTimeUtc">Capture time embedded by the recording device, when present.</param>
/// <param name="AudioCodec">Short name of the first audio stream's codec, or null when silent.</param>
/// <param name="AudioChannels">Channel count of the first audio stream.</param>
/// <param name="AudioSampleRateHz">Sample rate of the first audio stream.</param>
/// <param name="ErrorMessage">Set when the file could not be read; every other field is then null.</param>
public record ExtendedMediaInfo(
    long? BitrateBitsPerSecond = null,
    double? FrameRate = null,
    string? ContainerFormat = null,
    string? PixelFormat = null,
    DateTime? CreationTimeUtc = null,
    string? AudioCodec = null,
    int? AudioChannels = null,
    int? AudioSampleRateHz = null,
    string? ErrorMessage = null
);

/// <summary>
/// Optional capability for probes that can report extended container metadata for a single file.
/// Spec §4.2.
/// </summary>
/// <remarks>
/// Kept off <see cref="IMediaProbe"/> on purpose: that interface is on the scan path and is also
/// implemented by StubMediaProbe, so widening it would ripple into the scanner and its tests for a
/// feature neither one uses.
/// </remarks>
public interface IExtendedMediaProbe
{
    /// <summary>
    /// Reads container and stream metadata for one file without decoding frames. Spec §4.2.
    /// </summary>
    /// <param name="filePath">Absolute path of the video file to inspect.</param>
    /// <param name="cancellationToken">Cancels the read if the dialog closes first.</param>
    Task<ExtendedMediaInfo> GetExtendedInfoAsync(string filePath, CancellationToken cancellationToken = default);
}
