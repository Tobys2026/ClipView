using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using VideoSorter.App.Services;
using VideoSorter.Core.Models;
using VideoSorter.Media;

namespace VideoSorter.App.ViewModels;

// Implements spec §4.2 & §4.3: Display ViewModel for video items with static thumbnail and pure image-swapping hover preview
public partial class VideoDisplayModel : ObservableObject
{
    private readonly Video _video;
    private ImageSource? _primaryThumbnailSource;
    private List<ImageSource>? _loadedScrubFrames;

    public VideoDisplayModel(Video video)
    {
        _video = video ?? throw new ArgumentNullException(nameof(video));

        // Seed non-default property values (partial properties cannot carry an initializer)
        Status = VideoStatus.PendingProbe;
        DateModified = string.Empty;

        UpdateFrom(video);
    }

    public Video Model => _video;
    public long Id => _video.Id;
    public string Path => _video.Path;
    public string Filename => _video.Filename;
    public long SizeBytes => _video.SizeBytes;

    // Implements spec §4.7: Tags assigned to this video item
    [ObservableProperty]
    public partial ObservableCollection<Tag> Tags { get; set; } = new();

    public bool HasTags => Tags.Count > 0;

    // Implements spec §4.7: Replaces this item's tags, but only when they actually differ.
    // ObservableCollection.Clear raises a Reset unconditionally, even on an already-empty collection,
    // and the paged fetch calls this for every item on every page fetch - passing an empty sequence
    // for the majority of videos, which have no tags. Unguarded, that tore down and rebuilt the badge
    // ItemsControl on all ~100 items of a page for no change at all.
    public void SetTags(IEnumerable<Tag> tags)
    {
        var incoming = tags as IReadOnlyList<Tag> ?? tags?.ToList() ?? (IReadOnlyList<Tag>)Array.Empty<Tag>();

        if (Tags.Count == incoming.Count)
        {
            bool identical = true;
            for (int i = 0; i < incoming.Count; i++)
            {
                if (Tags[i].Id != incoming[i].Id)
                {
                    identical = false;
                    break;
                }
            }

            if (identical) return;
        }

        Tags.Clear();
        foreach (var t in incoming)
        {
            Tags.Add(t);
        }
        OnPropertyChanged(nameof(HasTags));
    }

    // Declared as partial properties rather than fields so the CsWinRT source generators can emit the
    // WinRT marshalling code that x:Bind needs (see MVVMTK0045). Defaults that differ from the CLR
    // default are assigned in the constructor, since partial properties cannot carry an initializer.
    [ObservableProperty]
    public partial string Status { get; set; }

    [ObservableProperty]
    public partial double DurationSeconds { get; set; }

    [ObservableProperty]
    public partial int ResolutionWidth { get; set; }

    [ObservableProperty]
    public partial int ResolutionHeight { get; set; }

    [ObservableProperty]
    public partial string? Codec { get; set; }

    [ObservableProperty]
    public partial string DateModified { get; set; }

    [ObservableProperty]
    public partial bool IsSelected { get; set; }

    [ObservableProperty]
    public partial bool HasThumbnail { get; set; }

    [ObservableProperty]
    public partial bool HasScrubStrip { get; set; }

    [ObservableProperty]
    public partial string? ThumbnailPath { get; set; }

    [ObservableProperty]
    public partial string? ScrubStripDirectory { get; set; }

    [ObservableProperty]
    public partial ImageSource? CurrentImageSource { get; set; }

    [ObservableProperty]
    public partial bool IsHovered { get; set; }

    public bool HasLoadedThumbnail => _primaryThumbnailSource != null;

    public int LoadedFrameCount => _loadedScrubFrames?.Count ?? 0;

    // Implements spec §4.2: Browsing - Formatted file size string (KB/MB/GB)
    public string FormattedSize
    {
        get
        {
            const double KB = 1024;
            const double MB = KB * 1024;
            const double GB = MB * 1024;

            if (SizeBytes >= GB)
                return $"{SizeBytes / GB:F2} GB";
            if (SizeBytes >= MB)
                return $"{SizeBytes / MB:F1} MB";
            if (SizeBytes >= KB)
                return $"{SizeBytes / KB:F0} KB";
            return $"{SizeBytes} B";
        }
    }

    // Implements spec §4.2: Browsing - Formatted duration string (hh:mm:ss) or status text
    public string FormattedDuration
    {
        get
        {
            if (Status == VideoStatus.PendingProbe) return "Pending...";
            if (Status == VideoStatus.Corrupt) return "Corrupt";
            if (Status == VideoStatus.PermissionDenied) return "No Access";

            var ts = TimeSpan.FromSeconds(DurationSeconds);
            return ts.TotalHours >= 1
                ? ts.ToString(@"hh\:mm\:ss")
                : ts.ToString(@"mm\:ss");
        }
    }

    // Implements spec §4.2: Browsing - Formatted resolution string (e.g., 1080p, 4K, 1920x1080)
    public string FormattedResolution
    {
        get
        {
            if (Status == VideoStatus.PendingProbe) return "--";
            if (Status == VideoStatus.Corrupt || Status == VideoStatus.PermissionDenied) return "--";
            if (ResolutionWidth == 0 || ResolutionHeight == 0) return "Unknown";

            if (ResolutionWidth >= 3840 || ResolutionHeight >= 2160)
                return $"4K ({ResolutionWidth}x{ResolutionHeight})";
            if (ResolutionHeight >= 1080 || ResolutionWidth >= 1920)
                return $"1080p ({ResolutionWidth}x{ResolutionHeight})";
            if (ResolutionHeight >= 720 || ResolutionWidth >= 1280)
                return $"720p ({ResolutionWidth}x{ResolutionHeight})";
            if (ResolutionHeight >= 480)
                return $"480p ({ResolutionWidth}x{ResolutionHeight})";

            return $"{ResolutionWidth}x{ResolutionHeight}";
        }
    }

    // Implements spec §4.2: Browsing - Formatted modification date
    public string FormattedDate
    {
        get
        {
            if (DateTime.TryParse(DateModified, out var dt))
            {
                return dt.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
            }
            return DateModified;
        }
    }

    // Implements spec §4.2: Browsing - Indicator for pending probe status
    public bool IsPendingProbe => Status == VideoStatus.PendingProbe;

    // Environment.GetFolderPath is a shell call (SHGetKnownFolderPath), and this used to be
    // evaluated inside InitializeCachePaths - i.e. once per item per page fetch, so a hundred shell
    // round-trips per page, on the UI thread, for a value that is fixed for the process.
    private static readonly string DefaultCacheBaseDir = System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "VideoSorter",
        "cache");

    // Cache key this model has already probed the disk for. UpdateFrom runs on every page fetch,
    // including re-fetches of items already realized, so without this the same three syscalls were
    // repeated for every item every time its page came back into view.
    private string? _probedCacheKey;
    private string? _queuedCacheKey;

    // Which lane the pending request went into. A tile whose page was loaded before its container
    // realized queues speculatively first and is then asked for again, at priority, by
    // ContainerContentChanging; without this the second request would be dropped as a duplicate and
    // the on-screen tile would stay stuck behind a page of prefetch. Spec §4.2, §4.3.
    private bool _queuedAtPriority;

    // Implements spec §4.3: Resolves thumbnail & scrub-strip cache paths from Phase 7 disk cache.
    // Path resolution is a hash and two string joins, so it stays inline; the disk probe and the
    // decode behind it are handed to the bounded tile queue. This method is called once per item per
    // page fetch, from the UI thread during layout - a 100-item page used to mean 300 blocking
    // syscalls before the page could render.
    public void InitializeCachePaths(string? cacheBaseDir = null) => InitializeCachePaths(cacheBaseDir, priority: false);

    /// <summary>
    /// Requests this tile's thumbnail ahead of all speculative prefetch work. Called when a container
    /// is realized into the viewport, which is the only moment anything actually knows the tile is on
    /// screen. Without this, loading was driven purely by page materialization and competed with
    /// prefetch on a newest-first queue, so visible tiles were serviced last and the thumbnail did not
    /// appear until the hover path - which bypasses the queue - forced an image onto the tile.
    /// Spec §4.2, §4.3.
    /// </summary>
    public void RequestThumbnailNow() => InitializeCachePaths(null, priority: true);

    /// <summary>
    /// Resolves the cache paths and queues the disk probe behind them. Spec §4.3.
    /// </summary>
    /// <param name="cacheBaseDir">Cache root override; defaults to the per-user cache directory.</param>
    /// <param name="priority">True when the request came from a realized, on-screen container.</param>
    private void InitializeCachePaths(string? cacheBaseDir, bool priority)
    {
        if (string.IsNullOrEmpty(Path) || string.IsNullOrEmpty(DateModified)) return;

        string cacheKey = MediaCacheManager.GenerateCacheKey(Path, DateModified, SizeBytes);
        string baseDir = cacheBaseDir ?? DefaultCacheBaseDir;

        string thumbPath = System.IO.Path.Combine(baseDir, "thumbnails", $"{cacheKey}.webp");
        string scrubDir = System.IO.Path.Combine(baseDir, "scrubstrips", cacheKey);

        ThumbnailPath = thumbPath;
        ScrubStripDirectory = scrubDir;

        // Re-probe only when the file identity changed, or when a previous eviction dropped the
        // decoded bitmap and the tile needs it back. A tile that already holds its bitmap is done
        // either way, so a viewport request for one costs nothing.
        //
        // A request already pending for this key is a duplicate unless it is sitting in the
        // speculative lane and this one comes from the viewport - then it is re-queued at priority
        // so the visible tile is not serviced behind a page of prefetch. ProbeAndLoadCacheAsync
        // re-checks _primaryThumbnailSource before decoding, so that duplicate costs one
        // File.Exists at worst.
        bool alreadyQueuedAtLeastAsUrgently =
            _queuedCacheKey == cacheKey && (_queuedAtPriority || !priority);

        if (_probedCacheKey == cacheKey
            && (_primaryThumbnailSource != null || alreadyQueuedAtLeastAsUrgently))
        {
            return;
        }

        _probedCacheKey = cacheKey;
        _queuedCacheKey = cacheKey;
        _queuedAtPriority = priority;

        TileWorkQueue.Shared.Enqueue(() => ProbeAndLoadCacheAsync(cacheKey, thumbPath, scrubDir), priority);
    }

    // Implements spec §4.3 & §6: Probes the disk cache and loads the thumbnail on a queue worker,
    // marshalling only the resulting property writes back to the UI thread.
    private async Task ProbeAndLoadCacheAsync(string cacheKey, string thumbPath, string scrubDir)
    {
        try
        {
            bool hasThumbnail = false;
            bool hasScrubStrip = false;

            try
            {
                hasThumbnail = File.Exists(thumbPath);
                hasScrubStrip = Directory.Exists(scrubDir) && Directory.EnumerateFiles(scrubDir, "frame_*.webp").Any();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Cache eviction can delete these underneath us; treat as simply not cached.
            }

            AppDispatcher.Enqueue(() =>
            {
                // A later UpdateFrom may have moved this model on to a different file already.
                if (_probedCacheKey != cacheKey) return;

                HasThumbnail = hasThumbnail;
                HasScrubStrip = hasScrubStrip;
            });

            if (hasThumbnail && _primaryThumbnailSource == null && _probedCacheKey == cacheKey)
            {
                await LoadThumbnailAsync();
                return;
            }

            // Nothing on disk for a video that was probed successfully means the cache entry was cleared
            // or LRU-evicted since. Nothing else in the app would ever rebuild it - the scanner's probe
            // pass only looks at pending_probe rows - so the tile would keep its placeholder for good.
            // The service dedupes, bounds its own concurrency, and gives up on files it cannot read, so
            // this cannot become a decode storm or an endless retry. Spec §4.3, §6.
            if (!hasThumbnail && _probedCacheKey == cacheKey)
            {
                ThumbnailRegenerationService.Shared?.Request(
                    Path,
                    Status,
                    onRegenerated: () => AppDispatcher.Enqueue(RequestThumbnailNow));
            }
        }
        finally
        {
            if (_queuedCacheKey == cacheKey)
            {
                _queuedCacheKey = null;
                _queuedAtPriority = false;
            }
        }
    }

    // Implements spec §4.3: Loads primary thumbnail asynchronously into BitmapImage without keeping disk file handle open
    public async Task LoadThumbnailAsync()
    {
        if (string.IsNullOrEmpty(ThumbnailPath) || !File.Exists(ThumbnailPath)) return;

        var bitmap = await LoadBitmapFromFileAsync(ThumbnailPath);
        if (bitmap != null)
        {
            AppDispatcher.Enqueue(() =>
            {
                _primaryThumbnailSource = bitmap;
                if (!IsHovered || _loadedScrubFrames == null)
                {
                    CurrentImageSource = _primaryThumbnailSource;
                }
            });
        }
    }

    // Implements spec §4.3 & §6: Loads cached scrub-strip frames into RAM when hover preview is active.
    // The directory enumeration runs on a worker: this is called from a DispatcherTimer tick, so the
    // Exists/GetFiles/OrderBy block ahead of the first await used to be three blocking syscalls on
    // the UI thread on every hover. The decodes themselves already marshal themselves back.
    public async Task LoadScrubStripFramesAsync(CancellationToken cancellationToken = default)
    {
        if (!HasScrubStrip || string.IsNullOrEmpty(ScrubStripDirectory)) return;

        string scrubDir = ScrubStripDirectory;

        var frameFiles = await Task.Run(() =>
        {
            try
            {
                if (!Directory.Exists(scrubDir)) return new List<string>();

                return Directory.GetFiles(scrubDir, "frame_*.webp")
                    .OrderBy(f => f, StringComparer.Ordinal)
                    .ToList();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Cache eviction can remove the directory between hover and tick.
                return new List<string>();
            }
        }, cancellationToken).ConfigureAwait(true);

        if (frameFiles.Count == 0 || cancellationToken.IsCancellationRequested) return;

        // One frame at a time rather than Task.WhenAll. Every decode marshals a BitmapImage
        // construction and SetSourceAsync onto the UI thread, so loading the strip in parallel put
        // the whole strip's worth of dispatches on the pump at once for each hovered tile - and a
        // sweep across a row of tiles multiplied that by every tile the pointer crossed. Going in
        // order also makes the cancellation check meaningful: leaving the tile now abandons the
        // remaining frames instead of only discarding them once they had all decoded. Spec §4.3, §6.
        var frames = new List<ImageSource>(frameFiles.Count);
        foreach (var frameFile in frameFiles)
        {
            if (cancellationToken.IsCancellationRequested) return;

            var bitmap = await LoadBitmapFromFileAsync(frameFile).ConfigureAwait(true);
            if (bitmap != null)
            {
                frames.Add(bitmap);
            }
        }

        // The pointer may have left the tile while the frames were decoding; installing them then
        // would pin a full strip of bitmaps for a tile nobody is looking at.
        if (cancellationToken.IsCancellationRequested) return;

        _loadedScrubFrames = frames;
    }

    private int _currentHoverFrameIndex = -1;

    // Implements spec §4.3: Sets current displayed frame by index during horizontal mouse scrubbing
    public void SetHoverFrameIndex(int index)
    {
        if (_loadedScrubFrames == null || _loadedScrubFrames.Count == 0) return;

        int clampedIndex = Math.Clamp(index, 0, _loadedScrubFrames.Count - 1);
        if (_currentHoverFrameIndex == clampedIndex) return;
        _currentHoverFrameIndex = clampedIndex;
        CurrentImageSource = _loadedScrubFrames[clampedIndex];
    }

    // Implements spec §4.3 & §6: Drops every decoded bitmap this item holds so the paged collection can
    // evict cold pages without retaining their thumbnails library-wide. The cache paths are kept, so a
    // later UpdateFrom/InitializeCachePaths reloads the thumbnail from disk on scroll-back.
    public void ReleaseImages()
    {
        // A hovered tile is actively displaying its frames; releasing underneath it would blank the tile.
        if (IsHovered) return;

        _currentHoverFrameIndex = -1;
        _loadedScrubFrames = null;
        _primaryThumbnailSource = null;
        CurrentImageSource = null;
    }

    // Implements spec §4.3: Clears loaded hover frames from RAM upon pointer exit for flat memory management
    public void ClearHoverFrames()
    {
        _currentHoverFrameIndex = -1;
        _loadedScrubFrames = null;
        IsHovered = false;
        CurrentImageSource = _primaryThumbnailSource;
    }

    // Helper: Loads WinUI 3 BitmapImage from file without keeping file stream handle open.
    // Marshals BitmapImage creation and SetSourceAsync back to the UI thread — both are
    // UI-thread-only COM objects and must not be touched from a background probe thread.
    private static async Task<BitmapImage?> LoadBitmapFromFileAsync(string filePath)
    {
        if (string.IsNullOrEmpty(filePath) || !File.Exists(filePath)) return null;

        try
        {
            // Read bytes on whichever thread we're on — File I/O is thread-safe
            byte[] bytes = await File.ReadAllBytesAsync(filePath);

            var dispatcher = AppDispatcher.DispatcherQueue;
            if (dispatcher == null) return null;

            // If we're already on the UI thread dispatch is not needed
            if (dispatcher.HasThreadAccess)
            {
                using var ms = new MemoryStream(bytes);
                var bitmap = new BitmapImage
                {
                    DecodePixelWidth = 320,
                    DecodePixelType = DecodePixelType.Logical
                };
                await bitmap.SetSourceAsync(ms.AsRandomAccessStream());
                return bitmap;
            }

            // Marshal bitmap creation and SetSourceAsync to the UI thread
            var tcs = new TaskCompletionSource<BitmapImage?>();
            bool enqueued = dispatcher.TryEnqueue(async () =>
            {
                try
                {
                    using var ms = new MemoryStream(bytes);
                    var bitmap = new BitmapImage
                    {
                        DecodePixelWidth = 320,
                        DecodePixelType = DecodePixelType.Logical
                    };
                    await bitmap.SetSourceAsync(ms.AsRandomAccessStream());
                    tcs.TrySetResult(bitmap);
                }
                catch (Exception ex)
                {
                    tcs.TrySetException(ex);
                }
            });

            if (!enqueued) return null;
            return await tcs.Task;
        }
        catch
        {
            return null;
        }
    }

    // Implements spec §4.2: Browsing - Updates model properties live from probe pass
    public void UpdateFrom(Video updatedVideo)
    {
        // Re-fetching a page calls this for items that are already up to date, so the derived
        // notifications below are raised only when something they read actually moved.
        bool pathOrFileChanged =
            !string.Equals(Path, updatedVideo.Path, StringComparison.Ordinal)
            || !string.Equals(Filename, updatedVideo.Filename, StringComparison.Ordinal);

        bool changed =
            pathOrFileChanged
            || !string.Equals(Status, updatedVideo.Status, StringComparison.Ordinal)
            || DurationSeconds != (updatedVideo.DurationSeconds ?? 0)
            || ResolutionWidth != (updatedVideo.ResolutionWidth ?? 0)
            || ResolutionHeight != (updatedVideo.ResolutionHeight ?? 0)
            || SizeBytes != updatedVideo.SizeBytes
            || !string.Equals(Codec, updatedVideo.Codec, StringComparison.Ordinal)
            || !string.Equals(DateModified, updatedVideo.DateModified, StringComparison.Ordinal);

        _video.Status = updatedVideo.Status;
        _video.DurationSeconds = updatedVideo.DurationSeconds;
        _video.ResolutionWidth = updatedVideo.ResolutionWidth;
        _video.ResolutionHeight = updatedVideo.ResolutionHeight;
        _video.SizeBytes = updatedVideo.SizeBytes;
        _video.Codec = updatedVideo.Codec;
        _video.DateModified = updatedVideo.DateModified;
        _video.Path = updatedVideo.Path;
        _video.Filename = updatedVideo.Filename;

        Status = updatedVideo.Status;
        DurationSeconds = updatedVideo.DurationSeconds ?? 0;
        ResolutionWidth = updatedVideo.ResolutionWidth ?? 0;
        ResolutionHeight = updatedVideo.ResolutionHeight ?? 0;
        Codec = updatedVideo.Codec;
        DateModified = updatedVideo.DateModified;

        if (pathOrFileChanged || _primaryThumbnailSource == null)
        {
            InitializeCachePaths();
        }

        if (!changed) return;

        OnPropertyChanged(nameof(SizeBytes));
        OnPropertyChanged(nameof(FormattedDuration));
        OnPropertyChanged(nameof(FormattedResolution));
        OnPropertyChanged(nameof(FormattedSize));
        OnPropertyChanged(nameof(FormattedDate));
        OnPropertyChanged(nameof(IsPendingProbe));
        if (pathOrFileChanged)
        {
            OnPropertyChanged(nameof(Path));
            OnPropertyChanged(nameof(Filename));
        }
    }
}

