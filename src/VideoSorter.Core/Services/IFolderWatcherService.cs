using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace VideoSorter.Core.Services;

// Implements spec §4.2: Browsing - Interface for live folder watching and periodic reconciliation service
public interface IFolderWatcherService : IDisposable
{
    // Implements spec §4.2: Raised when external filesystem changes or reconciliation update the video library
    event EventHandler? LibraryChanged;

    // Implements spec §4.2: Starts watching multiple source folders
    void StartWatching(IEnumerable<string> folderPaths);

    // Implements spec §4.2: Adds a single folder to the active FileSystemWatcher collection
    void AddFolder(string folderPath);

    // Implements spec §4.2: Removes a folder from the active FileSystemWatcher collection
    void RemoveFolder(string folderPath);

    // Implements spec §4.2: Runs a lightweight reconciliation scan across source folders to catch FSW buffer overflow drops
    Task ReconcileAsync(CancellationToken cancellationToken = default);

    // Implements spec §4.2: Gets active watcher count
    int WatchedFolderCount { get; }
}
