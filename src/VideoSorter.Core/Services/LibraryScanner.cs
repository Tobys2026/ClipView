using System.Diagnostics;
using VideoSorter.Core.Models;
using VideoSorter.Core.Repositories;

namespace VideoSorter.Core.Services;

// Implements spec §4.1: Scanning & Indexing - Two-Phase Library Scanner Service Implementation
public class LibraryScanner : ILibraryScanner
{
    private static readonly HashSet<string> SupportedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".mkv", ".webm", ".avi", ".mov", ".wmv", ".flv", ".m4v", ".ts", ".mxf", ".ogv", ".3gp"
    };

    // Implements spec §4.1: Helper to check if a file path has a supported video extension
    public static bool IsSupportedExtension(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        string ext = Path.GetExtension(path);
        return !string.IsNullOrEmpty(ext) && SupportedExtensions.Contains(ext);
    }

    private readonly ISourceFolderRepository _sourceFolderRepository;
    private readonly IVideoRepository _videoRepository;
    private readonly IMediaProbe _mediaProbe;
    private readonly int _maxConcurrency;

    public LibraryScanner(
        ISourceFolderRepository sourceFolderRepository,
        IVideoRepository videoRepository,
        IMediaProbe mediaProbe,
        int? maxConcurrency = null)
    {
        _sourceFolderRepository = sourceFolderRepository ?? throw new ArgumentNullException(nameof(sourceFolderRepository));
        _videoRepository = videoRepository ?? throw new ArgumentNullException(nameof(videoRepository));
        _mediaProbe = mediaProbe ?? throw new ArgumentNullException(nameof(mediaProbe));
        _maxConcurrency = maxConcurrency ?? Math.Clamp(Environment.ProcessorCount / 2, 2, 4);
    }

    // Implements spec §4.1: Scanning & Indexing - Executes two-phase scan across source folders
    public async Task<ScanResult> ScanAsync(
        IEnumerable<string> sourceFolderPaths,
        IProgress<ScanProgressReport>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var permissionDeniedErrors = new List<PermissionDeniedError>();
        var phase1Stopwatch = Stopwatch.StartNew();

        // 1. Validate paths & register source folders
        var folderList = new List<(string Path, long SourceFolderId)>();
        foreach (var rawPath in sourceFolderPaths)
        {
            ValidateLocalPath(rawPath);
            var normalizedPath = Path.GetFullPath(rawPath);

            var existingFolder = _sourceFolderRepository.GetByPath(normalizedPath);
            long folderId;
            if (existingFolder != null)
            {
                folderId = existingFolder.Id;
            }
            else
            {
                folderId = _sourceFolderRepository.Add(new SourceFolder
                {
                    Path = normalizedPath,
                    AddedDate = DateTime.UtcNow.ToString("o")
                });
            }
            folderList.Add((normalizedPath, folderId));
        }

        // 2. Phase 1: Fast filesystem walk.
        // Explicitly offloaded: everything above is cheap, but the walk itself is a recursive
        // directory enumeration plus batched inserts, and it all used to run synchronously before
        // this method's first await - i.e. on whichever thread called ScanAsync. The caller is a UI
        // click handler, so adding a folder froze the window for the whole walk and the progress
        // reports below could not be pumped. Spec §4.1, §6.
        var discoveredVideos = new List<Video>();
        var walkProgressThrottle = new ProgressThrottle();

        await Task.Run(() =>
        {
            var pendingBatch = new List<Video>();
            const int batchSize = 500;

            foreach (var (rootPath, sourceFolderId) in folderList)
            {
                cancellationToken.ThrowIfCancellationRequested();
                WalkDirectory(
                    rootPath,
                    sourceFolderId,
                    discoveredVideos,
                    pendingBatch,
                    batchSize,
                    permissionDeniedErrors,
                    progress,
                    walkProgressThrottle,
                    cancellationToken);
            }

            if (pendingBatch.Count > 0)
            {
                _videoRepository.AddRange(pendingBatch);
                pendingBatch.Clear();
            }
        }, cancellationToken).ConfigureAwait(false);

        phase1Stopwatch.Stop();

        progress?.Report(new ScanProgressReport
        {
            Phase = ScanPhase.Phase1_FilesystemScan,
            TotalFilesDiscovered = discoveredVideos.Count,
            FilesProcessed = discoveredVideos.Count,
            CurrentFilePath = null,
            PermissionDeniedErrors = permissionDeniedErrors
        });

        // 3. Phase 2: Background Media Probe Pass
        var phase2Stopwatch = Stopwatch.StartNew();
        var pendingVideos = _videoRepository.GetByStatus(VideoStatus.PendingProbe).ToList();
        int processedCount = 0;
        int corruptCount = 0;

        if (pendingVideos.Count > 0)
        {
            using var semaphore = new SemaphoreSlim(_maxConcurrency, _maxConcurrency);
            var tasks = new List<Task>();

            // Phase 2 reported once per probed file, unthrottled, while phase 1 has always been rate
            // limited. Each report is a dispatcher callback that updates a row and can queue tile
            // work, so on a large library they arrived faster than the UI thread could drain them
            // and the window stopped responding for the length of the probe pass. Spec §4.1, §6.
            var probeProgressThrottle = new ProgressThrottle();
            var probedBatch = new List<Video>();

            foreach (var video in pendingVideos)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await semaphore.WaitAsync(cancellationToken);

                tasks.Add(Task.Run(async () =>
                {
                    try
                    {
                        var probeResult = await _mediaProbe.ProbeAsync(video.Path, cancellationToken);
                        if (probeResult.IsCorrupt)
                        {
                            video.Status = VideoStatus.Corrupt;
                            Interlocked.Increment(ref corruptCount);
                        }
                        else
                        {
                            video.Status = VideoStatus.Ok;
                            video.DurationSeconds = probeResult.DurationSeconds;
                            video.ResolutionWidth = probeResult.ResolutionWidth;
                            video.ResolutionHeight = probeResult.ResolutionHeight;
                            video.Codec = probeResult.Codec;
                        }

                        // Writes only the columns this probe produced. Update() writes all thirteen
                        // from this Video snapshot, which was read before a probe that can take
                        // minutes - long enough for a rename or a watcher event to have moved the
                        // row on. Writing the stale path back silently reverted those. Spec §4.1.
                        _videoRepository.UpdateProbeResults(
                            video.Id,
                            video.Status,
                            video.DurationSeconds,
                            video.ResolutionWidth,
                            video.ResolutionHeight,
                            video.Codec);

                        var currentProcessed = Interlocked.Increment(ref processedCount);

                        if (progress != null)
                        {
                            // The batch and the throttle are both read-modify-write and several
                            // probe tasks run at once, so the decision to flush is taken under one
                            // lock and the report itself is raised outside it.
                            List<Video>? flush = null;
                            lock (probedBatch)
                            {
                                probedBatch.Add(video);
                                if (probeProgressThrottle.ShouldReport())
                                {
                                    flush = new List<Video>(probedBatch);
                                    probedBatch.Clear();
                                }
                            }

                            if (flush != null)
                            {
                                progress.Report(new ScanProgressReport
                                {
                                    Phase = ScanPhase.Phase2_MediaProbe,
                                    TotalFilesDiscovered = pendingVideos.Count,
                                    FilesProcessed = currentProcessed,
                                    CurrentFilePath = video.Path,
                                    ProbedVideos = flush,
                                    PermissionDeniedErrors = permissionDeniedErrors
                                });
                            }
                        }
                    }
                    finally
                    {
                        semaphore.Release();
                    }
                }, cancellationToken));
            }

            await Task.WhenAll(tasks);

            // Whatever accumulated since the last throttled flush would otherwise never reach the
            // grid, leaving the final few tiles showing pending metadata until something else
            // refreshed them.
            if (progress != null)
            {
                List<Video> tail;
                lock (probedBatch)
                {
                    tail = new List<Video>(probedBatch);
                    probedBatch.Clear();
                }

                if (tail.Count > 0)
                {
                    progress.Report(new ScanProgressReport
                    {
                        Phase = ScanPhase.Phase2_MediaProbe,
                        TotalFilesDiscovered = pendingVideos.Count,
                        FilesProcessed = processedCount,
                        ProbedVideos = tail,
                        PermissionDeniedErrors = permissionDeniedErrors
                    });
                }
            }
        }

        phase2Stopwatch.Stop();

        return new ScanResult
        {
            DiscoveredCount = discoveredVideos.Count,
            PermissionDeniedCount = permissionDeniedErrors.Count,
            CorruptCount = corruptCount,
            Phase1Duration = phase1Stopwatch.Elapsed,
            Phase2Duration = phase2Stopwatch.Elapsed,
            PermissionDeniedErrors = permissionDeniedErrors
        };
    }

    // Implements spec §5: Explicit Non-Goals - Local paths only, reject UNC/network paths
    private static void ValidateLocalPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new ArgumentException("Path cannot be empty.", nameof(path));

        if (path.StartsWith(@"\\", StringComparison.Ordinal) || new Uri(path).IsUnc)
        {
            throw new ArgumentException($"Network and UNC paths are not supported in v1: '{path}'. Only local paths are supported.", nameof(path));
        }
    }

    // Implements spec §4.1: Scanning & Indexing - Rate limits Phase 1 progress reports. The walk
    // discovers files far faster than any UI can render them, and every report is marshalled onto
    // the dispatcher; the caller always reports the final count once the walk completes.
    private sealed class ProgressThrottle
    {
        private const int IntervalMs = 100;
        private long _nextReportTicks;

        public bool ShouldReport()
        {
            long now = Environment.TickCount64;
            if (now < _nextReportTicks) return false;

            _nextReportTicks = now + IntervalMs;
            return true;
        }
    }

    // Implements spec §4.1: Scanning & Indexing - Recursive directory walk with reparse point skipping and permission handling
    private void WalkDirectory(
        string currentDirPath,
        long sourceFolderId,
        List<Video> discoveredVideos,
        List<Video> pendingBatch,
        int batchSize,
        List<PermissionDeniedError> permissionDeniedErrors,
        IProgress<ScanProgressReport>? progress,
        ProgressThrottle progressThrottle,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        DirectoryInfo dirInfo;
        try
        {
            dirInfo = new DirectoryInfo(currentDirPath);
            if (!dirInfo.Exists) return;

            // Skip reparse points (junctions/symlinks) to avoid stepping outside source root or infinite loops
            if ((dirInfo.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                return;
            }
        }
        catch (UnauthorizedAccessException ex)
        {
            RecordPermissionDenied(currentDirPath, ex.Message, sourceFolderId, permissionDeniedErrors);
            return;
        }
        catch (Exception ex) when (ex is IOException or System.Security.SecurityException)
        {
            RecordPermissionDenied(currentDirPath, ex.Message, sourceFolderId, permissionDeniedErrors);
            return;
        }

        // Process files in current directory
        try
        {
            foreach (var fileInfo in dirInfo.EnumerateFiles())
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (!SupportedExtensions.Contains(fileInfo.Extension))
                    continue;

                // Check file-level reparse points
                if ((fileInfo.Attributes & FileAttributes.ReparsePoint) != 0)
                    continue;

                var video = new Video
                {
                    Path = fileInfo.FullName,
                    Filename = fileInfo.Name,
                    SizeBytes = fileInfo.Length,
                    DateModified = fileInfo.LastWriteTimeUtc.ToString("o"),
                    DateCreated = fileInfo.CreationTimeUtc.ToString("o"),
                    Status = VideoStatus.PendingProbe,
                    SourceFolderId = sourceFolderId
                };

                discoveredVideos.Add(video);
                pendingBatch.Add(video);

                if (pendingBatch.Count >= batchSize)
                {
                    _videoRepository.AddRange(pendingBatch);
                    pendingBatch.Clear();
                }

                if (progress != null && progressThrottle.ShouldReport())
                {
                    progress.Report(new ScanProgressReport
                    {
                        Phase = ScanPhase.Phase1_FilesystemScan,
                        TotalFilesDiscovered = discoveredVideos.Count,
                        FilesProcessed = discoveredVideos.Count,
                        CurrentFilePath = fileInfo.FullName,
                        PermissionDeniedErrors = permissionDeniedErrors
                    });
                }
            }
        }
        catch (UnauthorizedAccessException ex)
        {
            RecordPermissionDenied(currentDirPath, ex.Message, sourceFolderId, permissionDeniedErrors);
        }

        // Process subdirectories
        try
        {
            foreach (var subDir in dirInfo.EnumerateDirectories())
            {
                cancellationToken.ThrowIfCancellationRequested();

                // Skip reparse points / junctions
                if ((subDir.Attributes & FileAttributes.ReparsePoint) != 0)
                    continue;

                WalkDirectory(
                    subDir.FullName,
                    sourceFolderId,
                    discoveredVideos,
                    pendingBatch,
                    batchSize,
                    permissionDeniedErrors,
                    progress,
                    progressThrottle,
                    cancellationToken);
            }
        }
        catch (UnauthorizedAccessException ex)
        {
            RecordPermissionDenied(currentDirPath, ex.Message, sourceFolderId, permissionDeniedErrors);
        }
    }

    private void RecordPermissionDenied(
        string path,
        string message,
        long sourceFolderId,
        List<PermissionDeniedError> permissionDeniedErrors)
    {
        permissionDeniedErrors.Add(new PermissionDeniedError(path, message));

        var errorVideo = new Video
        {
            Path = path,
            Filename = Path.GetFileName(path) ?? path,
            SizeBytes = 0,
            DateModified = DateTime.UtcNow.ToString("o"),
            DateCreated = DateTime.UtcNow.ToString("o"),
            Status = VideoStatus.PermissionDenied,
            SourceFolderId = sourceFolderId
        };

        try
        {
            _videoRepository.Add(errorVideo);
        }
        catch
        {
            // Ignore DB duplicate key if already recorded
        }
    }
}
