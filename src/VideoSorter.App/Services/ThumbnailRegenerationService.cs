using System;
using System.Collections.Concurrent;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using VideoSorter.Core.Services;

namespace VideoSorter.App.Services;

/// <summary>
/// Rebuilds a single video's disk cache entry on demand when its thumbnail has gone missing.
/// Spec §4.3, §6.
/// </summary>
/// <remarks>
/// Generation otherwise happens in exactly one place: LibraryScanner's phase-2 probe pass, filtered
/// to rows with status = pending_probe. A video that has already been probed is therefore never
/// looked at again, so once its cached .webp disappears - Settings' "Clear Cache", or the 5 GB LRU
/// eviction in MediaCacheManager - the tile is left with a placeholder permanently, with no way back
/// short of deleting and re-adding the source folder. This closes that gap without touching the scan
/// pipeline.
/// </remarks>
public sealed class ThumbnailRegenerationService
{
    /// <summary>Process-wide instance, or null before the view model composes it. Spec §4.3.</summary>
    public static ThumbnailRegenerationService? Shared { get; private set; }

    /// <summary>
    /// Composes the shared instance around the app's probe. Called once during view-model setup.
    /// Spec §4.3.
    /// </summary>
    /// <param name="probe">The media probe that writes thumbnails and scrub strips to the disk cache.</param>
    public static void Initialize(IMediaProbe probe)
    {
        Shared = new ThumbnailRegenerationService(probe);
    }

    // Same bound as the scanner's probe pass and the tile queue: decode work is the expensive thing
    // in this app and all of it stays inside one small, fixed budget. Spec §6.
    private static readonly int MaxConcurrency = Math.Clamp(Environment.ProcessorCount / 2, 2, 4);

    // A library whose cache was just cleared would otherwise queue a regeneration for every tile the
    // user scrolls past. Past this many outstanding requests new ones are dropped; the tiles that
    // matter ask again when their container is next realized.
    private const int MaxOutstanding = 96;

    private readonly IMediaProbe _probe;
    private readonly SemaphoreSlim _gate = new(MaxConcurrency, MaxConcurrency);

    // Dedupes concurrent requests for the same file, and remembers the ones that could not be
    // rebuilt so a corrupt or unreadable video is not re-decoded every time it scrolls into view.
    private readonly ConcurrentDictionary<string, byte> _inFlight = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> _failed = new(StringComparer.OrdinalIgnoreCase);

    private ThumbnailRegenerationService(IMediaProbe probe)
    {
        _probe = probe ?? throw new ArgumentNullException(nameof(probe));
    }

    /// <summary>
    /// Regenerates the cache entry for one video, invoking the callback only when a thumbnail was
    /// actually produced. Spec §4.3, §6.
    /// </summary>
    /// <param name="videoPath">Absolute path of the video whose cache entry is missing.</param>
    /// <param name="status">The video's stored status; corrupt and inaccessible files are skipped.</param>
    /// <param name="onRegenerated">Invoked on a background thread after a successful rebuild.</param>
    public void Request(string videoPath, string status, Action onRegenerated)
    {
        if (string.IsNullOrEmpty(videoPath)) return;

        // A file the probe has already rejected, or one still queued for the scanner's own pass, is
        // not this service's problem.
        if (status != VideoSorter.Core.Models.VideoStatus.Ok) return;

        if (_failed.ContainsKey(videoPath)) return;
        if (_inFlight.Count >= MaxOutstanding) return;
        if (!_inFlight.TryAdd(videoPath, 0)) return;

        _ = Task.Run(() => RegenerateAsync(videoPath, onRegenerated));
    }

    /// <summary>
    /// Runs one probe under the concurrency gate and reports whether the thumbnail came back.
    /// Spec §4.3, §6.
    /// </summary>
    private async Task RegenerateAsync(string videoPath, Action onRegenerated)
    {
        try
        {
            // Cheap pre-check before paying for the semaphore slot: a video that has been moved or
            // deleted since the last scan cannot be probed, and the folder watcher will update the
            // row soon enough.
            if (!File.Exists(videoPath))
            {
                _failed.TryAdd(videoPath, 0);
                return;
            }

            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                var result = await _probe.ProbeAsync(videoPath).ConfigureAwait(false);

                if (result.IsCorrupt || string.IsNullOrEmpty(result.ThumbnailPath))
                {
                    _failed.TryAdd(videoPath, 0);
                    return;
                }

                onRegenerated();
            }
            finally
            {
                _gate.Release();
            }
        }
        catch (Exception ex)
        {
            // One unreadable file must not take down the worker or retry forever.
            _failed.TryAdd(videoPath, 0);
            Serilog.Log.Warning(ex, "Thumbnail regeneration failed for {Path}", videoPath);
        }
        finally
        {
            _inFlight.TryRemove(videoPath, out _);
        }
    }
}
