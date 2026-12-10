using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using VideoSorter.Core.Models;
using VideoSorter.Core.Repositories;

namespace VideoSorter.Core.Services;

// Implements spec §4.2: Browsing - Live folder watching service with debounced batching, self-initiated suppression, reconciliation scan, and deterministic disposal
public class FolderWatcherService : IFolderWatcherService
{
    private readonly ISourceFolderRepository _sourceFolderRepository;
    private readonly IVideoRepository _videoRepository;
    private readonly ConcurrentDictionary<string, FileSystemWatcher> _watchers = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentQueue<FileSystemEventArgs> _eventBuffer = new();
    private readonly Timer _debounceTimer;
    private readonly Timer? _reconciliationTimer;
    private readonly int _debounceMs;
    private volatile bool _isDisposed;

    // Implements spec §4.2: Event raised whenever external changes or reconciliation modify the library DB
    public event EventHandler? LibraryChanged;

    public int WatchedFolderCount => _watchers.Count;

    public FolderWatcherService(
        ISourceFolderRepository sourceFolderRepository,
        IVideoRepository videoRepository,
        int debounceMs = 300,
        // The reconciliation pass is a full recursive re-enumeration of every source folder plus a
        // full row read per folder. It exists purely as a backstop for FileSystemWatcher buffer
        // overflow - the watchers themselves catch changes within the debounce window - so running
        // it every 30s meant a large library was being re-walked essentially without pause, forever.
        // Five minutes still bounds how long an overflow can go unnoticed. Spec §4.2.
        int reconciliationIntervalSeconds = 300)
    {
        _sourceFolderRepository = sourceFolderRepository ?? throw new ArgumentNullException(nameof(sourceFolderRepository));
        _videoRepository = videoRepository ?? throw new ArgumentNullException(nameof(videoRepository));
        _debounceMs = debounceMs;

        // Debounce timer processes accumulated events after a quiet period
        _debounceTimer = new Timer(OnDebounceTimerElapsed, null, Timeout.Infinite, Timeout.Infinite);

        // Periodic reconciliation scan timer runs as backstop against FSW buffer overflow
        if (reconciliationIntervalSeconds > 0)
        {
            TimeSpan interval = TimeSpan.FromSeconds(reconciliationIntervalSeconds);
            _reconciliationTimer = new Timer(_ => _ = SafeReconcileAsync(), null, interval, interval);
        }
    }

    // Implements spec §4.2: Starts watching multiple source folders
    public void StartWatching(IEnumerable<string> folderPaths)
    {
        if (folderPaths == null) return;
        foreach (var path in folderPaths)
        {
            AddFolder(path);
        }
    }

    // Implements spec §4.2: Adds a single source folder to active FileSystemWatcher instances
    public void AddFolder(string folderPath)
    {
        if (string.IsNullOrWhiteSpace(folderPath) || _isDisposed) return;

        string normalized = Path.GetFullPath(folderPath);
        if (_watchers.ContainsKey(normalized) || !Directory.Exists(normalized)) return;

        try
        {
            var watcher = new FileSystemWatcher(normalized)
            {
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.CreationTime,
                IncludeSubdirectories = true,
                InternalBufferSize = 64 * 1024, // 64KB max buffer size to minimize overflow risk
                EnableRaisingEvents = true
            };

            watcher.Created += OnFileSystemEvent;
            watcher.Deleted += OnFileSystemEvent;
            watcher.Changed += OnFileSystemEvent;
            watcher.Renamed += OnRenamedEvent;
            watcher.Error += OnWatcherError;

            _watchers[normalized] = watcher;
        }
        catch
        {
            // Ignore watcher setup failures for unreadable directories
        }
    }

    // Implements spec §4.2: Removes a folder watcher deterministically
    public void RemoveFolder(string folderPath)
    {
        if (string.IsNullOrWhiteSpace(folderPath)) return;
        string normalized = Path.GetFullPath(folderPath);

        if (_watchers.TryRemove(normalized, out var watcher))
        {
            DisposeWatcher(watcher);
        }
    }

    private long _firstEventTicks;

    // Implements spec §4.2: Handles incoming FileSystemWatcher events and queues them for debounced batching with a max-wait cap
    private void OnFileSystemEvent(object sender, FileSystemEventArgs e)
    {
        if (_isDisposed) return;
        _eventBuffer.Enqueue(e);

        long now = Environment.TickCount64;
        if (Interlocked.CompareExchange(ref _firstEventTicks, now, 0) == 0)
        {
            _debounceTimer.Change(_debounceMs, Timeout.Infinite);
        }
        else
        {
            long elapsed = now - Interlocked.Read(ref _firstEventTicks);
            const long MaxWaitMs = 2000;
            if (elapsed >= MaxWaitMs)
            {
                _debounceTimer.Change(0, Timeout.Infinite);
            }
            else
            {
                _debounceTimer.Change(_debounceMs, Timeout.Infinite);
            }
        }
    }

    // Implements spec §4.2: Handles incoming Renamed FileSystemWatcher events and queues them
    private void OnRenamedEvent(object sender, RenamedEventArgs e)
    {
        OnFileSystemEvent(sender, e);
    }

    // Implements spec §4.2: Handles FSW buffer overflow error by triggering immediate reconciliation scan
    private void OnWatcherError(object sender, ErrorEventArgs e)
    {
        if (_isDisposed) return;
        _ = ReconcileAsync();
    }

    // Implements spec §4.2: Process queued events after debounce interval elapses
    private void OnDebounceTimerElapsed(object? state)
    {
        Interlocked.Exchange(ref _firstEventTicks, 0);
        if (_isDisposed) return;

        var events = new List<FileSystemEventArgs>();
        while (_eventBuffer.TryDequeue(out var e))
        {
            events.Add(e);
        }

        if (events.Count == 0) return;

        bool dbChanged = ProcessEventBatch(events);
        if (dbChanged)
        {
            LibraryChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    // Implements spec §4.2: Processes a batch of FileSystemWatcher events with self-initiated suppression and extension filtering
    private bool ProcessEventBatch(IEnumerable<FileSystemEventArgs> events)
    {
        bool dbChanged = false;

        foreach (var e in events)
        {
            string fullPath = Path.GetFullPath(e.FullPath);

            // Self-initiated suppression: Skip events generated by the app's own command layer
            if (InFlightOperationTracker.IsTracked(fullPath))
            {
                continue;
            }

            if (e is RenamedEventArgs re)
            {
                string oldPath = Path.GetFullPath(re.OldFullPath);
                if (InFlightOperationTracker.IsTracked(oldPath))
                {
                    continue;
                }

                dbChanged |= ProcessRenameEvent(oldPath, fullPath);
            }
            else if (e.ChangeType == WatcherChangeTypes.Deleted)
            {
                if (LibraryScanner.IsSupportedExtension(fullPath))
                {
                    // A video file: one row, by path. It cannot also be a directory, so the
                    // prefix delete below would only ever scan the table for nothing.
                    dbChanged |= ProcessDeleteEvent(fullPath);
                }
                else
                {
                    dbChanged |= ProcessDirectoryDeleteEvent(fullPath);
                }
            }
            else if (e.ChangeType == WatcherChangeTypes.Created || e.ChangeType == WatcherChangeTypes.Changed)
            {
                if (LibraryScanner.IsSupportedExtension(fullPath))
                {
                    dbChanged |= ProcessCreateOrChangeEvent(fullPath);
                }
            }
        }

        return dbChanged;
    }

    // Helper method to check if fullPath resides strictly within sourceFolderPath
    private static bool IsInSourceFolder(string fullPath, string sourceFolderPath)
    {
        if (string.IsNullOrWhiteSpace(fullPath) || string.IsNullOrWhiteSpace(sourceFolderPath))
            return false;

        string folderPath = sourceFolderPath;
        if (!folderPath.EndsWith(Path.DirectorySeparatorChar.ToString(), StringComparison.Ordinal) &&
            !folderPath.EndsWith(Path.AltDirectorySeparatorChar.ToString(), StringComparison.Ordinal))
        {
            folderPath += Path.DirectorySeparatorChar;
        }

        return fullPath.StartsWith(folderPath, StringComparison.OrdinalIgnoreCase);
    }

    // Implements spec §4.2: Processes external file creation or modification
    private bool ProcessCreateOrChangeEvent(string fullPath)
    {
        try
        {
            if (!File.Exists(fullPath)) return false;

            var existing = _videoRepository.GetByPath(fullPath);
            var fi = new FileInfo(fullPath);

            if (existing == null)
            {
                // Find matching source folder ID
                var sourceFolder = _sourceFolderRepository.GetAll()
                    .FirstOrDefault(f => IsInSourceFolder(fullPath, f.Path));

                if (sourceFolder == null) return false;

                var newVideo = new Video
                {
                    Path = fullPath,
                    Filename = fi.Name,
                    SizeBytes = fi.Length,
                    DateModified = fi.LastWriteTimeUtc.ToString("o"),
                    DateCreated = fi.CreationTimeUtc.ToString("o"),
                    Status = "pending_probe",
                    SourceFolderId = sourceFolder.Id
                };

                _videoRepository.Add(newVideo);
                return true;
            }
            else
            {
                string newMtime = fi.LastWriteTimeUtc.ToString("o");
                if (existing.SizeBytes != fi.Length || !string.Equals(existing.DateModified, newMtime, StringComparison.Ordinal))
                {
                    existing.SizeBytes = fi.Length;
                    existing.DateModified = newMtime;
                    existing.Status = VideoStatus.PendingProbe;
                    _videoRepository.Update(existing);
                    return true;
                }
                return false;
            }
        }
        catch
        {
            return false;
        }
    }

    // Implements spec §4.2: Processes external file deletion
    private bool ProcessDeleteEvent(string fullPath)
    {
        try
        {
            var existing = _videoRepository.GetByPath(fullPath);
            if (existing != null)
            {
                _videoRepository.Delete(existing.Id);
                return true;
            }
        }
        catch
        {
            // Ignore DB deletion exceptions
        }
        return false;
    }

    // Implements spec §4.2: Processes external directory deletion by removing all contained video DB records immediately
    private bool ProcessDirectoryDeleteEvent(string fullPath)
    {
        try
        {
            string dirPrefix = fullPath;
            if (!dirPrefix.EndsWith(Path.DirectorySeparatorChar.ToString(), StringComparison.Ordinal) &&
                !dirPrefix.EndsWith(Path.AltDirectorySeparatorChar.ToString(), StringComparison.Ordinal))
            {
                dirPrefix += Path.DirectorySeparatorChar;
            }

            // One prefixed DELETE rather than GetAll() + a delete per row. This runs for every
            // delete event, including plain file deletes, so removing a folder of 500 files used to
            // load the entire Videos table 500 times.
            return _videoRepository.DeleteByPathPrefix(dirPrefix) > 0;
        }
        catch
        {
            return false;
        }
    }

    // Implements spec §4.2: Processes external file rename
    private bool ProcessRenameEvent(string oldPath, string newPath)
    {
        try
        {
            var existing = _videoRepository.GetByPath(oldPath);
            if (existing != null)
            {
                if (LibraryScanner.IsSupportedExtension(newPath) && File.Exists(newPath))
                {
                    existing.Path = newPath;
                    existing.Filename = Path.GetFileName(newPath);
                    _videoRepository.Update(existing);
                    return true;
                }
                else
                {
                    _videoRepository.Delete(existing.Id);
                    return true;
                }
            }
            else if (LibraryScanner.IsSupportedExtension(newPath) && File.Exists(newPath))
            {
                return ProcessCreateOrChangeEvent(newPath);
            }
        }
        catch
        {
            // Ignore DB rename exceptions
        }
        return false;
    }

    // Guards against overlapping reconciliation passes. The 30s timer and the FSW buffer-overflow
    // handler both start one, and on a large library a pass can outlast the interval — so runs used
    // to stack up, each walking every source folder recursively and writing to the same database.
    private int _reconcileInFlight;

    // Implements spec §4.2: Lightweight reconciliation scan backstop comparing disk state vs database state.
    // The body runs on a worker rather than inline: this used to return Task.CompletedTask after
    // doing the entire recursive walk synchronously, so the "async" signature bound whichever thread
    // called it - the timer thread on a schedule, and the FileSystemWatcher's own callback thread on
    // a buffer overflow, where blocking it drops further events. Spec §4.2, §6.
    public async Task ReconcileAsync(CancellationToken cancellationToken = default)
    {
        if (_isDisposed) return;

        if (Interlocked.CompareExchange(ref _reconcileInFlight, 1, 0) != 0)
        {
            // A pass is already running; it will observe anything this one would have.
            return;
        }

        try
        {
            await Task.Run(() => ReconcileCore(cancellationToken), cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            Interlocked.Exchange(ref _reconcileInFlight, 0);
        }
    }

    private void ReconcileCore(CancellationToken cancellationToken)
    {
        bool changed = false;
        var sourceFolders = _sourceFolderRepository.GetAll();

        foreach (var folder in sourceFolders)
        {
            if (cancellationToken.IsCancellationRequested) break;
            // A pass can outlive the service on shutdown; stop walking rather than writing to a
            // database the owning view-model has already torn down. Spec §6.
            if (_isDisposed) break;
            if (!Directory.Exists(folder.Path)) continue;

            var diskFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                var files = EnumerateFilesWithoutReparsePoints(folder.Path);
                foreach (var f in files)
                {
                    diskFiles.Add(Path.GetFullPath(f));
                }
            }
            catch
            {
                continue;
            }

            var dbVideos = _videoRepository.GetBySourceFolderId(folder.Id).ToList();
            var dbPaths = new HashSet<string>(dbVideos.Select(v => Path.GetFullPath(v.Path)), StringComparer.OrdinalIgnoreCase);

            // Add disk files missed by FSW
            foreach (var diskPath in diskFiles)
            {
                if (!dbPaths.Contains(diskPath))
                {
                    if (InFlightOperationTracker.IsTracked(diskPath)) continue;

                    try
                    {
                        var fi = new FileInfo(diskPath);
                        if (fi.Exists)
                        {
                            var video = new Video
                            {
                                Path = diskPath,
                                Filename = fi.Name,
                                SizeBytes = fi.Length,
                                DateModified = fi.LastWriteTimeUtc.ToString("o"),
                                DateCreated = fi.CreationTimeUtc.ToString("o"),
                                Status = "pending_probe",
                                SourceFolderId = folder.Id
                            };
                            _videoRepository.Add(video);
                            changed = true;
                        }
                    }
                    catch
                    {
                        // Ignore file read exceptions
                    }
                }
            }

            // Remove DB records no longer on disk
            foreach (var dbVideo in dbVideos)
            {
                string fullDbPath = Path.GetFullPath(dbVideo.Path);
                if (!diskFiles.Contains(fullDbPath))
                {
                    if (InFlightOperationTracker.IsTracked(fullDbPath)) continue;

                    if (!File.Exists(fullDbPath))
                    {
                        _videoRepository.Delete(dbVideo.Id);
                        changed = true;
                    }
                }
            }
        }

        if (changed)
        {
            LibraryChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private async Task SafeReconcileAsync()
    {
        try
        {
            await ReconcileAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Serilog.Log.Error(ex, "Periodic folder reconciliation scan encountered an error");
        }
    }


    // Implements spec §4.2: Disposes watcher resources deterministically
    private void DisposeWatcher(FileSystemWatcher watcher)
    {
        try
        {
            watcher.EnableRaisingEvents = false;
            watcher.Created -= OnFileSystemEvent;
            watcher.Deleted -= OnFileSystemEvent;
            watcher.Changed -= OnFileSystemEvent;
            watcher.Renamed -= OnRenamedEvent;
            watcher.Error -= OnWatcherError;
            watcher.Dispose();
        }
        catch
        {
            // Ignore disposal exceptions
        }
    }

    private static IEnumerable<string> EnumerateFilesWithoutReparsePoints(string rootPath)
    {
        var stack = new Stack<string>();
        stack.Push(rootPath);

        while (stack.Count > 0)
        {
            string dir = stack.Pop();
            DirectoryInfo dirInfo;
            try
            {
                dirInfo = new DirectoryInfo(dir);
                if (!dirInfo.Exists || (dirInfo.Attributes & FileAttributes.ReparsePoint) != 0)
                    continue;
            }
            catch
            {
                continue;
            }

            FileInfo[] files;
            try
            {
                files = dirInfo.GetFiles();
            }
            catch
            {
                continue;
            }

            foreach (var file in files)
            {
                if ((file.Attributes & FileAttributes.ReparsePoint) != 0)
                    continue;

                if (LibraryScanner.IsSupportedExtension(file.Extension))
                {
                    yield return file.FullName;
                }
            }

            DirectoryInfo[] subDirs;
            try
            {
                subDirs = dirInfo.GetDirectories();
            }
            catch
            {
                continue;
            }

            foreach (var subDir in subDirs)
            {
                if ((subDir.Attributes & FileAttributes.ReparsePoint) == 0)
                {
                    stack.Push(subDir.FullName);
                }
            }
        }
    }

    // Implements spec §4.2: Deterministic disposal implementation
    public void Dispose()
    {
        if (_isDisposed) return;
        _isDisposed = true;

        _reconciliationTimer?.Dispose();
        _debounceTimer.Dispose();

        foreach (var watcher in _watchers.Values)
        {
            DisposeWatcher(watcher);
        }
        _watchers.Clear();
        while (_eventBuffer.TryDequeue(out _)) { }
    }
}
