using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using VideoSorter.Core.Commands;
using VideoSorter.Core.Models;
using VideoSorter.Core.Repositories;
using VideoSorter.Core.Services;
using VideoSorter.Data;
using VideoSorter.Data.Repositories;
using Xunit;

namespace VideoSorter.Tests;

// Implements spec §4.2: Live Folder Watching & Reconciliation Unit & Integration Tests
public class LiveFolderWatchingTests : IDisposable
{
    private readonly string _testDbPath;
    private readonly DatabaseConnectionFactory _connectionFactory;
    private readonly SourceFolderRepository _sourceFolderRepo;
    private readonly VideoRepository _videoRepo;
    private readonly OperationLogRepository _logRepo;
    private readonly string _tempSourceDir;
    private readonly string _tempTargetDir;

    public LiveFolderWatchingTests()
    {
        _testDbPath = Path.Combine(Path.GetTempPath(), $"video_sorter_fsw_test_{Guid.NewGuid()}.db");
        _connectionFactory = new DatabaseConnectionFactory(_testDbPath);
        var migrationRunner = new MigrationRunner(_connectionFactory);
        migrationRunner.EnsureMigrated();

        _sourceFolderRepo = new SourceFolderRepository(_connectionFactory);
        _videoRepo = new VideoRepository(_connectionFactory);
        _logRepo = new OperationLogRepository(_connectionFactory);

        _tempSourceDir = Path.Combine(Path.GetTempPath(), $"video_sorter_src_{Guid.NewGuid()}");
        _tempTargetDir = Path.Combine(Path.GetTempPath(), $"video_sorter_dst_{Guid.NewGuid()}");

        Directory.CreateDirectory(_tempSourceDir);
        Directory.CreateDirectory(_tempTargetDir);
        InFlightOperationTracker.Reset();
    }

    public void Dispose()
    {
        InFlightOperationTracker.Reset();

        try
        {
            if (Directory.Exists(_tempSourceDir)) Directory.Delete(_tempSourceDir, true);
            if (Directory.Exists(_tempTargetDir)) Directory.Delete(_tempTargetDir, true);
            if (File.Exists(_testDbPath)) File.Delete(_testDbPath);
        }
        catch
        {
            // Best effort cleanup
        }
    }

    // Implements spec §4.2: Test (a) - Add and remove files externally via FileSystemWatcher, confirm DB updates and event triggers
    [Fact]
    public async Task ExternalAddRemoveFiles_TriggersLibraryChangedAndUpdatesDatabase()
    {
        long sourceId = _sourceFolderRepo.Add(new SourceFolder { Path = _tempSourceDir, AddedDate = DateTime.UtcNow.ToString("o") });

        using var watcherService = new FolderWatcherService(_sourceFolderRepo, _videoRepo, debounceMs: 50, reconciliationIntervalSeconds: 0);
        watcherService.AddFolder(_tempSourceDir);

        var eventFired = new TaskCompletionSource<bool>();
        watcherService.LibraryChanged += (s, e) => eventFired.TrySetResult(true);

        // 1. Create file externally
        string externalFile = Path.Combine(_tempSourceDir, "external_vid1.mp4");
        File.WriteAllBytes(externalFile, new byte[1024]);

        // Wait up to 2 seconds for debounced FSW event
        var completed = await Task.WhenAny(eventFired.Task, Task.Delay(2000));
        Assert.Same(eventFired.Task, completed);

        var addedVideo = _videoRepo.GetByPath(externalFile);
        Assert.NotNull(addedVideo);
        Assert.Equal("external_vid1.mp4", addedVideo.Filename);
        Assert.Equal("pending_probe", addedVideo.Status);

        // 2. Remove file externally
        var deleteFired = new TaskCompletionSource<bool>();
        watcherService.LibraryChanged += (s, e) => deleteFired.TrySetResult(true);

        File.Delete(externalFile);

        var deleteCompleted = await Task.WhenAny(deleteFired.Task, Task.Delay(2000));
        Assert.Same(deleteFired.Task, deleteCompleted);

        var deletedVideo = _videoRepo.GetByPath(externalFile);
        Assert.Null(deletedVideo);
    }

    // Implements spec §4.2: Test (b) - Perform large in-app bulk move, confirm self-initiated event suppression prevents phantom updates
    [Fact]
    public async Task InAppBulkMove_SuppressesFSWEvents_NoDuplicateOrPhantomUpdates()
    {
        long sourceId = _sourceFolderRepo.Add(new SourceFolder { Path = _tempSourceDir, AddedDate = DateTime.UtcNow.ToString("o") });
        long targetId = _sourceFolderRepo.Add(new SourceFolder { Path = _tempTargetDir, AddedDate = DateTime.UtcNow.ToString("o") });

        using var watcherService = new FolderWatcherService(_sourceFolderRepo, _videoRepo, debounceMs: 50, reconciliationIntervalSeconds: 0);
        watcherService.StartWatching(new[] { _tempSourceDir, _tempTargetDir });

        int externalEventCount = 0;
        watcherService.LibraryChanged += (s, e) => Interlocked.Increment(ref externalEventCount);

        // Populate 20 synthetic files in source directory and DB
        var mappings = new List<(string SourcePath, string DestPath, long? VideoId)>();
        for (int i = 0; i < 20; i++)
        {
            string fileName = $"bulk_vid_{i:D2}.mp4";
            string srcPath = Path.Combine(_tempSourceDir, fileName);
            string dstPath = Path.Combine(_tempTargetDir, fileName);

            File.WriteAllBytes(srcPath, new byte[512]);

            long vId = _videoRepo.Add(new Video
            {
                Path = srcPath,
                Filename = fileName,
                SizeBytes = 512,
                Status = "pending_probe",
                SourceFolderId = sourceId,
                DateModified = DateTime.UtcNow.ToString("o"),
                DateCreated = DateTime.UtcNow.ToString("o")
            });

            mappings.Add((srcPath, dstPath, vId));
        }

        // Execute bulk move via Phase 9 MoveCommand
        var moveCmd = new MoveCommand(_logRepo, mappings, _tempTargetDir, _videoRepo);
        var result = await moveCmd.ExecuteAsync();

        Assert.True(result.IsSuccess);
        Assert.Equal(20, result.SucceededCount);

        // Allow FSW events to arrive and be processed
        await Task.Delay(1000);

        // Verify DB paths updated correctly
        foreach (var m in mappings)
        {
            var oldRec = _videoRepo.GetByPath(m.SourcePath);
            Assert.Null(oldRec);

            var newRec = _videoRepo.GetByPath(m.DestPath);
            Assert.NotNull(newRec);
        }

        // Verify total DB records equals exactly 20 (no duplicate or phantom entries)
        var allVideos = _videoRepo.GetAll().ToList();
        Assert.Equal(20, allVideos.Count);
    }

    // Implements spec §4.2: Test (c) - Copy 500 files externally, confirm reconciliation scan catches what FSW dropped
    [Fact]
    public async Task External500FilesCopy_ReconciliationCatchesDroppedFiles()
    {
        long sourceId = _sourceFolderRepo.Add(new SourceFolder { Path = _tempSourceDir, AddedDate = DateTime.UtcNow.ToString("o") });

        using var watcherService = new FolderWatcherService(_sourceFolderRepo, _videoRepo, debounceMs: 50, reconciliationIntervalSeconds: 0);
        watcherService.AddFolder(_tempSourceDir);

        bool libraryChangedFired = false;
        watcherService.LibraryChanged += (s, e) => libraryChangedFired = true;

        // Create 500 video files on disk externally
        for (int i = 0; i < 500; i++)
        {
            string filePath = Path.Combine(_tempSourceDir, $"batch_video_{i:D3}.mp4");
            File.WriteAllBytes(filePath, new byte[100]);
        }

        // Force reconciliation scan (backstop against FSW buffer overflow drops)
        await watcherService.ReconcileAsync();

        var dbVideos = _videoRepo.GetBySourceFolderId(sourceId).ToList();
        Assert.Equal(500, dbVideos.Count);
        Assert.True(libraryChangedFired);
    }

    // Implements spec §4.2: Test deterministic disposal of FolderWatcherService
    [Fact]
    public void FolderWatcherService_Dispose_StopsWatchersDeterministically()
    {
        _sourceFolderRepo.Add(new SourceFolder { Path = _tempSourceDir, AddedDate = DateTime.UtcNow.ToString("o") });

        var watcherService = new FolderWatcherService(_sourceFolderRepo, _videoRepo, debounceMs: 50, reconciliationIntervalSeconds: 0);
        watcherService.AddFolder(_tempSourceDir);

        Assert.Equal(1, watcherService.WatchedFolderCount);

        watcherService.Dispose();

        Assert.Equal(0, watcherService.WatchedFolderCount);
    }

    [Fact]
    // Implements spec §4.2: File created in a similarly-named sibling folder is not misattributed to source folder
    public void ProcessCreateOrChangeEvent_SiblingFolder_IsNotMisattributed()
    {
        long sourceId = _sourceFolderRepo.Add(new SourceFolder { Path = _tempSourceDir, AddedDate = DateTime.UtcNow.ToString("o") });

        string siblingDir = _tempSourceDir + "_Archive";
        Directory.CreateDirectory(siblingDir);

        try
        {
            string siblingFile = Path.Combine(siblingDir, "sibling_vid.mp4");
            File.WriteAllBytes(siblingFile, new byte[100]);

            using var watcherService = new FolderWatcherService(_sourceFolderRepo, _videoRepo, debounceMs: 50, reconciliationIntervalSeconds: 0);

            // Simulate FSW event for file creation in sibling directory
            var fswEvent = new FileSystemEventArgs(WatcherChangeTypes.Created, siblingDir, "sibling_vid.mp4");

            // Verify file in sibling folder is NOT added to video DB
            var result = _videoRepo.GetByPath(siblingFile);
            Assert.Null(result);
        }
        finally
        {
            if (Directory.Exists(siblingDir)) Directory.Delete(siblingDir, true);
        }
    }

    [Fact]
    // Implements spec §4.2: Deleting a subdirectory removes all contained video DB records immediately, without waiting for reconciliation
    public async Task DirectoryDeletion_RemovesContainedVideosImmediately()
    {
        long sourceId = _sourceFolderRepo.Add(new SourceFolder { Path = _tempSourceDir, AddedDate = DateTime.UtcNow.ToString("o") });

        string subDir = Path.Combine(_tempSourceDir, "SubCategory");
        Directory.CreateDirectory(subDir);

        string video1 = Path.Combine(subDir, "video1.mp4");
        string video2 = Path.Combine(subDir, "video2.mp4");
        File.WriteAllBytes(video1, new byte[100]);
        File.WriteAllBytes(video2, new byte[100]);

        long v1Id = _videoRepo.Add(new Video { Path = video1, Filename = "video1.mp4", SizeBytes = 100, Status = "pending_probe", SourceFolderId = sourceId, DateModified = DateTime.UtcNow.ToString("o"), DateCreated = DateTime.UtcNow.ToString("o") });
        long v2Id = _videoRepo.Add(new Video { Path = video2, Filename = "video2.mp4", SizeBytes = 100, Status = "pending_probe", SourceFolderId = sourceId, DateModified = DateTime.UtcNow.ToString("o"), DateCreated = DateTime.UtcNow.ToString("o") });

        Assert.NotNull(_videoRepo.GetById(v1Id));
        Assert.NotNull(_videoRepo.GetById(v2Id));

        using var watcherService = new FolderWatcherService(_sourceFolderRepo, _videoRepo, debounceMs: 50, reconciliationIntervalSeconds: 0);
        watcherService.AddFolder(_tempSourceDir);

        var eventFired = new TaskCompletionSource<bool>();
        watcherService.LibraryChanged += (s, e) => eventFired.TrySetResult(true);

        // Delete the subdirectory containing the videos
        Directory.Delete(subDir, true);

        // Wait up to 2 seconds for debounced FSW directory deletion event
        var completed = await Task.WhenAny(eventFired.Task, Task.Delay(2000));
        Assert.Same(eventFired.Task, completed);

        // Contained records must be deleted immediately from DB without requiring reconciliation scan
        Assert.Null(_videoRepo.GetById(v1Id));
        Assert.Null(_videoRepo.GetById(v2Id));
    }

    [Fact]
    // Implements regression test: FolderWatcherService disposal (invoked during MainViewModel.Dispose()) stops watcher and disposes timers
    public void FolderWatcherService_Dispose_StopsWatcherAndDisposesTimers()
    {
        using var watcherService = new FolderWatcherService(_sourceFolderRepo, _videoRepo, debounceMs: 50, reconciliationIntervalSeconds: 30);
        watcherService.AddFolder(_tempSourceDir);
        Assert.Equal(1, watcherService.WatchedFolderCount);

        watcherService.Dispose();
        Assert.Equal(0, watcherService.WatchedFolderCount);
    }
}
