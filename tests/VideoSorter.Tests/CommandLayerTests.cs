using System.Security;
using Microsoft.Data.Sqlite;
using VideoSorter.Core.Commands;
using VideoSorter.Core.Models;
using VideoSorter.Core.Repositories;
using VideoSorter.Core.Services;
using VideoSorter.Data;
using VideoSorter.Data.Repositories;
using Xunit;

namespace VideoSorter.Tests;

// Implements spec §4.4: Command Layer & Operation Journal Unit Tests
public class CommandLayerTests : IDisposable
{
    private readonly string _dbPath;
    private readonly DatabaseConnectionFactory _connectionFactory;
    private readonly OperationLogRepository _logRepo;
    private readonly VideoRepository _videoRepo;
    private readonly TagRepository _tagRepo;
    private readonly SourceFolderRepository _sourceFolderRepo;
    private readonly string _testDir;

    public CommandLayerTests()
    {
        _dbPath = Path.Combine(Path.GetTempPath(), $"videosorter_test_command_{Guid.NewGuid()}.db");
        _connectionFactory = new DatabaseConnectionFactory(_dbPath);
        var runner = new MigrationRunner(_connectionFactory);
        runner.EnsureMigrated();

        _logRepo = new OperationLogRepository(_connectionFactory);
        _videoRepo = new VideoRepository(_connectionFactory);
        _tagRepo = new TagRepository(_connectionFactory);
        _sourceFolderRepo = new SourceFolderRepository(_connectionFactory);

        _testDir = Path.Combine(Path.GetTempPath(), $"videosorter_test_files_{Guid.NewGuid()}");
        Directory.CreateDirectory(_testDir);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (File.Exists(_dbPath))
        {
            try { File.Delete(_dbPath); } catch { }
        }
        if (Directory.Exists(_testDir))
        {
            try { Directory.Delete(_testDir, recursive: true); } catch { }
        }
    }

    private string CreateTempFile(string fileName, string content = "test content")
    {
        var filePath = Path.Combine(_testDir, fileName);
        File.WriteAllText(filePath, content);
        return filePath;
    }

    [Fact]
    // Implements spec §4.4: Move Command - Successful batch move and full undo
    public void MoveCommand_SuccessfulBatch_And_Undo()
    {
        var sourceFile1 = CreateTempFile("file1.mp4");
        var sourceFile2 = CreateTempFile("file2.mp4");
        var targetFolder = Path.Combine(_testDir, "TargetFolder");

        var mappings = new List<(string SourcePath, string DestPath, long? VideoId)>
        {
            (sourceFile1, Path.Combine(targetFolder, "file1.mp4"), null),
            (sourceFile2, Path.Combine(targetFolder, "file2.mp4"), null)
        };

        var command = new MoveCommand(_logRepo, mappings, targetFolder);
        var result = command.Execute();

        Assert.True(result.IsSuccess);
        Assert.Equal(2, result.SucceededCount);
        Assert.NotNull(command.LogId);

        var logHeader = _logRepo.GetHeaderById(command.LogId.Value);
        Assert.NotNull(logHeader);
        Assert.Equal("committed", logHeader.Status);

        Assert.False(File.Exists(sourceFile1));
        Assert.False(File.Exists(sourceFile2));
        Assert.True(File.Exists(Path.Combine(targetFolder, "file1.mp4")));
        Assert.True(File.Exists(Path.Combine(targetFolder, "file2.mp4")));

        // Undo
        var undoResult = command.Undo();
        Assert.True(undoResult.IsSuccess);
        Assert.Equal(2, undoResult.SucceededCount);

        var undoHeader = _logRepo.GetHeaderById(command.LogId.Value);
        Assert.Equal("reverted", undoHeader?.Status);

        Assert.True(File.Exists(sourceFile1));
        Assert.True(File.Exists(sourceFile2));
        Assert.False(File.Exists(Path.Combine(targetFolder, "file1.mp4")));
        Assert.False(File.Exists(Path.Combine(targetFolder, "file2.mp4")));
    }

    [Fact]
    // Implements spec §4.4: Copy Command - Successful batch copy and full undo
    public void CopyCommand_SuccessfulBatch_And_Undo()
    {
        var sourceFile = CreateTempFile("copy_me.mp4");
        var targetFolder = Path.Combine(_testDir, "CopyTarget");
        var destFile = Path.Combine(targetFolder, "copy_me.mp4");

        var mappings = new List<(string SourcePath, string DestPath, long? VideoId)>
        {
            (sourceFile, destFile, null)
        };

        var command = new CopyCommand(_logRepo, mappings, targetFolder);
        var result = command.Execute();

        Assert.True(result.IsSuccess);
        Assert.True(File.Exists(sourceFile));
        Assert.True(File.Exists(destFile));

        // Undo copy deletes destination file
        var undoResult = command.Undo();
        Assert.True(undoResult.IsSuccess);
        Assert.True(File.Exists(sourceFile));
        Assert.False(File.Exists(destFile));
    }

    [Fact]
    // Implements spec §4.4: Rename Command - Rename execution and undo
    public void RenameCommand_Successful_And_Undo()
    {
        var sourceFile = CreateTempFile("old_name.mp4");
        var targetFolder = _testDir;
        var newName = "new_name.mp4";
        var destFile = Path.Combine(targetFolder, newName);

        var command = new RenameCommand(_logRepo, sourceFile, newName);
        var result = command.Execute();

        Assert.True(result.IsSuccess);
        Assert.False(File.Exists(sourceFile));
        Assert.True(File.Exists(destFile));

        // Undo
        var undoResult = command.Undo();
        Assert.True(undoResult.IsSuccess);
        Assert.True(File.Exists(sourceFile));
        Assert.False(File.Exists(destFile));
    }

    [Fact]
    // Implements spec §4.6: Delete Command - Recycle Bin deletion execution and exclusion from undo stack
    public void DeleteCommand_RecycleBin_Execution_And_UndoExclusion()
    {
        var sourceFile = CreateTempFile("delete_me.mp4");

        var targets = new List<(string SourcePath, long? VideoId)> { (sourceFile, null) };
        var command = new DeleteCommand(_logRepo, targets, isPermanent: false);

        var result = command.Execute();
        Assert.True(result.IsSuccess);
        Assert.False(File.Exists(sourceFile));

        // Recycle Bin deletes are excluded from undo stack per spec §4.6
        var undoResult = command.Undo();
        Assert.False(undoResult.IsSuccess);
        Assert.Contains("excluded from the app's undo stack", undoResult.ErrorMessage);
    }

    [Fact]
    // Implements spec §4.4 & §4.7: Tag Command - Bulk tagging execution and undo
    public void TagCommand_SuccessfulBatch_And_Undo()
    {
        var sfId = _sourceFolderRepo.Add(new SourceFolder { Path = @"C:\TestFolder", AddedDate = DateTime.UtcNow.ToString("o") });
        var vid = _videoRepo.Add(new Video
        {
            Path = @"C:\TestFolder\video.mp4",
            Filename = "video.mp4",
            SizeBytes = 1000,
            DateModified = DateTime.UtcNow.ToString("o"),
            DateCreated = DateTime.UtcNow.ToString("o"),
            Status = "ok",
            SourceFolderId = sfId
        });

        var tagId = _tagRepo.AddTag(new Tag { Name = "Action", Color = "#FF0000" });

        var targets = new List<(long VideoId, string SourcePath)> { (vid, @"C:\TestFolder\video.mp4") };
        var command = new TagCommand(_logRepo, _tagRepo, targets, tagId, isApplying: true);

        var result = command.Execute();
        Assert.True(result.IsSuccess);

        var tagsForVid = _tagRepo.GetTagsForVideo(vid).ToList();
        Assert.Single(tagsForVid);
        Assert.Equal(tagId, tagsForVid[0].Id);

        // Undo
        var undoResult = command.Undo();
        Assert.True(undoResult.IsSuccess);
        Assert.Empty(_tagRepo.GetTagsForVideo(vid));
    }

    [Fact]
    // Implements spec §4.4 & §4.5: SmartSort Command - Metadata smart sorting across all criteria and atomic undo
    public void SmartSortCommand_AllCriteria_And_Undo()
    {
        var sfId = _sourceFolderRepo.Add(new SourceFolder { Path = _testDir, AddedDate = DateTime.UtcNow.ToString("o") });
        var sourceFile = CreateTempFile("smart_video.mp4");
        var video = new Video
        {
            Path = sourceFile,
            Filename = "smart_video.mp4",
            DurationSeconds = 120, // Under 5 min
            ResolutionWidth = 1920,
            ResolutionHeight = 1080,
            SizeBytes = 50 * 1024 * 1024,
            DateModified = "2026-08-07T12:00:00Z",
            DateCreated = "2026-08-07T12:00:00Z",
            Status = "ok",
            SourceFolderId = sfId
        };
        video.Id = _videoRepo.Add(video);

        var targetRoot = Path.Combine(_testDir, "SmartSortRoot");
        var items = new List<(Video Video, string SourcePath)> { (video, sourceFile) };

        var command = new SmartSortCommand(_logRepo, items, targetRoot, SmartSortCriterion.Resolution, videoRepo: _videoRepo);
        var result = command.Execute();

        Assert.True(result.IsSuccess);
        var expectedDest = Path.Combine(targetRoot, "1920x1080", "smart_video.mp4");
        Assert.True(File.Exists(expectedDest));
        Assert.False(File.Exists(sourceFile));

        // Undo
        var undoResult = command.Undo();
        Assert.True(undoResult.IsSuccess);
        Assert.True(File.Exists(sourceFile));
        Assert.False(File.Exists(expectedDest));
    }

    [Fact]
    // Implements spec §4.4 & §4.5: SmartSort Command - Destination conflict resolution ensures all files survive and journal reflects post-rename path
    public void SmartSortCommand_ConflictResolution_BothFilesSurvive_And_JournalReflectsPostRenamePath()
    {
        var sfId = _sourceFolderRepo.Add(new SourceFolder { Path = _testDir, AddedDate = DateTime.UtcNow.ToString("o") });

        // 1. Setup target directory with a pre-existing file in the computed destination subfolder (1920x1080)
        var targetRoot = Path.Combine(_testDir, "SmartSortConflictRoot");
        var destFolder = Path.Combine(targetRoot, "1920x1080");
        Directory.CreateDirectory(destFolder);
        var existingDestFile = Path.Combine(destFolder, "collision_video.mp4");
        File.WriteAllText(existingDestFile, "existing destination file content");

        // 2. Setup incoming source file with same filename and 1920x1080 resolution
        var sourceFile = CreateTempFile("collision_video.mp4", "new incoming video content");
        var video = new Video
        {
            Path = sourceFile,
            Filename = "collision_video.mp4",
            DurationSeconds = 120,
            ResolutionWidth = 1920,
            ResolutionHeight = 1080,
            SizeBytes = 50 * 1024 * 1024,
            DateModified = "2026-08-07T12:00:00Z",
            DateCreated = "2026-08-07T12:00:00Z",
            Status = "ok",
            SourceFolderId = sfId
        };
        video.Id = _videoRepo.Add(video);

        var items = new List<(Video Video, string SourcePath)> { (video, sourceFile) };

        // 3. Execute SmartSort with Auto-Rename conflict resolution callback
        var command = new SmartSortCommand(
            _logRepo,
            items,
            targetRoot,
            SmartSortCriterion.Resolution,
            videoRepo: _videoRepo,
            promptUserCallback: _ => Task.FromResult(new ConflictResolution(ConflictDecision.Rename, false)));

        var result = command.Execute();

        // 4. Verification: batch succeeds without throwing IOException
        Assert.True(result.IsSuccess);
        Assert.Equal(1, result.SucceededCount);

        // 5. Verification: BOTH files survive
        Assert.True(File.Exists(existingDestFile), "Pre-existing destination file must survive.");
        Assert.Equal("existing destination file content", File.ReadAllText(existingDestFile));

        var renamedDestFile = Path.Combine(destFolder, "collision_video (1).mp4");
        Assert.True(File.Exists(renamedDestFile), "Incoming file must be moved to auto-renamed destination path.");
        Assert.Equal("new incoming video content", File.ReadAllText(renamedDestFile));
        Assert.False(File.Exists(sourceFile), "Source file should have been moved.");

        // 6. Verification: Operation journal reflects actual resolved destination (post-rename), not originally computed one
        Assert.NotNull(command.LogId);
        var logRecord = _logRepo.GetRecordById(command.LogId.Value);
        Assert.NotNull(logRecord);
        Assert.Single(logRecord.Entries);
        Assert.Equal(renamedDestFile, logRecord.Entries[0].DestPath);
        Assert.NotEqual(existingDestFile, logRecord.Entries[0].DestPath);

        // 7. Verification: Video repository was updated to post-rename path
        var updatedVideo = _videoRepo.GetById(video.Id);
        Assert.NotNull(updatedVideo);
        Assert.Equal(renamedDestFile, updatedVideo.Path);
        Assert.Equal("collision_video (1).mp4", updatedVideo.Filename);

        // 8. Verification: Single undo reverses the move cleanly, restoring incoming file to source and leaving original intact
        var undoResult = command.Undo();
        Assert.True(undoResult.IsSuccess);
        Assert.True(File.Exists(sourceFile));
        Assert.False(File.Exists(renamedDestFile));
        Assert.True(File.Exists(existingDestFile));
        Assert.Equal("existing destination file content", File.ReadAllText(existingDestFile));
    }

    [Fact]
    // Implements spec §4.5 & §9.3: SmartSort Command - Subfolder calculation for Duration, FileDate (Month & Week), and FileSize
    public void SmartSortCommand_ComputeSubfolderName_AllCriteria()
    {
        var video = new Video
        {
            DurationSeconds = 180,
            ResolutionWidth = 1280,
            ResolutionHeight = 720,
            SizeBytes = 200 * 1024 * 1024,
            DateModified = "2026-08-07T12:00:00Z"
        };

        Assert.Equal("1280x720", SmartSortCommand.ComputeSubfolderName(video, SmartSortCriterion.Resolution, "dummy.mp4"));
        Assert.Equal("2–5 min", SmartSortCommand.ComputeSubfolderName(video, SmartSortCriterion.DurationBucket, "dummy.mp4"));
        Assert.Equal("2026-08", SmartSortCommand.ComputeSubfolderName(video, SmartSortCriterion.FileDateMonth, "dummy.mp4"));
        Assert.Equal("2026-W32", SmartSortCommand.ComputeSubfolderName(video, SmartSortCriterion.FileDateWeek, "dummy.mp4"));
        Assert.Equal("100MB–1GB", SmartSortCommand.ComputeSubfolderName(video, SmartSortCriterion.FileSize, "dummy.mp4"));
    }

    [Fact]
    // Implements spec §4.4: Path Safety - Rejects path traversal attempts outside target directory
    public void PathSafetyValidator_RejectsTraversalAttempts()
    {
        var targetFolder = Path.Combine(_testDir, "TargetFolder");
        Directory.CreateDirectory(targetFolder);

        var maliciousDest = Path.Combine(targetFolder, "..", "..", "malicious.txt");

        Assert.Throws<SecurityException>(() =>
        {
            PathSafetyValidator.ValidateDestinationPath(maliciousDest, targetFolder);
        });
    }

    [Fact]
    // Implements spec §4.4: Rename Command - Path traversal returns Failure result cleanly without throwing unhandled exception
    public void RenameCommand_PathTraversal_ReturnsFailureWithoutCrashing()
    {
        var sourceFile = CreateTempFile("source.mp4");

        var command = new RenameCommand(
            _logRepo,
            sourceFile,
            @"..\..\evil.mp4");

        var result = command.Execute();

        Assert.False(result.IsSuccess);
        Assert.Contains("Path traversal attempt rejected", result.ErrorMessage);
    }

    [Fact]
    // Implements spec §4.6: Delete Command - A target outside every managed root is refused and left on disk
    public void DeleteCommand_TargetOutsideAllowedRoots_IsRejectedAndFileSurvives()
    {
        var outsideDir = Path.Combine(Path.GetTempPath(), $"videosorter_outside_{Guid.NewGuid()}");
        Directory.CreateDirectory(outsideDir);
        var outsideFile = Path.Combine(outsideDir, "not_ours.mp4");
        File.WriteAllText(outsideFile, "test content");

        try
        {
            var targets = new List<(string SourcePath, long? VideoId)> { (outsideFile, null) };
            var command = new DeleteCommand(
                _logRepo,
                targets,
                isPermanent: true,
                allowedRoots: new[] { _testDir });

            var result = command.Execute();

            Assert.False(result.IsSuccess);
            Assert.True(File.Exists(outsideFile));
            Assert.Contains(result.Errors, e => e.Contains("outside every added source folder"));

            // Nothing was journaled, so crash recovery has no rejected operation to replay.
            Assert.Null(command.LogId);
        }
        finally
        {
            try { Directory.Delete(outsideDir, recursive: true); } catch { }
        }
    }

    [Fact]
    // Implements spec §4.6: Delete Command - A target inside a managed root still deletes normally
    public void DeleteCommand_TargetInsideAllowedRoots_Deletes()
    {
        var sourceFile = CreateTempFile("inside_root.mp4");

        var targets = new List<(string SourcePath, long? VideoId)> { (sourceFile, null) };
        var command = new DeleteCommand(
            _logRepo,
            targets,
            isPermanent: true,
            allowedRoots: new[] { _testDir });

        var result = command.Execute();

        Assert.True(result.IsSuccess);
        Assert.False(File.Exists(sourceFile));
    }

    [Fact]
    // Implements spec §4.6: Delete Command - Recycle Bin targets over the shell's MAX_PATH limit report why
    public void DeleteCommand_RecycleBinPathOverShellLimit_ReportsActionableError()
    {
        // Never created on disk: the limit is checked before the file is ever touched.
        var overLongPath = Path.Combine(_testDir, new string('a', 260) + ".mp4");

        var targets = new List<(string SourcePath, long? VideoId)> { (overLongPath, null) };
        var command = new DeleteCommand(
            _logRepo,
            targets,
            isPermanent: false,
            allowedRoots: new[] { _testDir });

        var result = command.Execute();

        Assert.False(result.IsSuccess);
        Assert.Contains(result.Errors, e => e.Contains("260-character limit"));
    }

    [Fact]
    // Implements spec §4.6: Path Safety - Relative and network deletion targets are refused outright
    public void ValidateDeletionPath_RelativeAndUncTargets_AreRejected()
    {
        var roots = new[] { _testDir };

        Assert.Throws<SecurityException>(() =>
            PathSafetyValidator.ValidateDeletionPath(@"..\..\evil.mp4", roots));

        Assert.Throws<SecurityException>(() =>
            PathSafetyValidator.ValidateDeletionPath(@"\\server\share\evil.mp4", roots));

        // Sanity: a real path under the root is accepted.
        var ok = PathSafetyValidator.ValidateDeletionPath(Path.Combine(_testDir, "fine.mp4"), roots);
        Assert.StartsWith(_testDir, ok, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    // Implements spec §4.4: Move Command - Marks status partially_committed on partial failure
    public void MoveCommand_PartialFailure_MarksPartiallyCommitted()
    {
        var validFile = CreateTempFile("valid.mp4");
        var missingFile = Path.Combine(_testDir, "missing.mp4");
        var targetFolder = Path.Combine(_testDir, "PartialTarget");

        var mappings = new List<(string SourcePath, string DestPath, long? VideoId)>
        {
            (validFile, Path.Combine(targetFolder, "valid.mp4"), null),
            (missingFile, Path.Combine(targetFolder, "missing.mp4"), null)
        };

        var command = new MoveCommand(_logRepo, mappings, targetFolder);
        var result = command.Execute();

        Assert.True(result.IsSuccess); // SucceededCount > 0
        Assert.Equal(1, result.SucceededCount);
        Assert.Equal(1, result.FailedCount);

        var logHeader = _logRepo.GetHeaderById(command.LogId!.Value);
        Assert.Equal("partially_committed", logHeader?.Status);
    }

    [Fact]
    // Implements spec §4.4: Crash Recovery - Simulates mid-operation crash after journal write and resumes
    public void CrashRecovery_SimulatedMidOperationCrash_Resume()
    {
        var sourceFile = CreateTempFile("crash_resume.mp4");
        var targetFolder = Path.Combine(_testDir, "CrashTarget");
        var destFile = Path.Combine(targetFolder, "crash_resume.mp4");

        var command = new MoveCommand(
            _logRepo,
            new[] { (sourceFile, destFile, (long?)null) },
            targetFolder,
            onBeforeFilesystemOp: () =>
            {
                // Simulate crash mid-operation after journal write
                throw new InvalidOperationException("Simulated crash mid-operation!");
            });

        Assert.Throws<InvalidOperationException>(() => command.Execute());

        // Verify journal entry was recorded with status = pending
        var pendingOps = new CrashRecoveryService(_logRepo).GetPendingOperations();
        Assert.Single(pendingOps);
        Assert.Equal("pending", pendingOps[0].Header.Status);

        // File is still at source
        Assert.True(File.Exists(sourceFile));
        Assert.False(File.Exists(destFile));

        // Perform Resume Recovery
        var recoveryService = new CrashRecoveryService(_logRepo);
        var resumeResult = recoveryService.ResumeOperation(pendingOps[0].Header.Id);

        Assert.True(resumeResult.IsSuccess);
        Assert.False(File.Exists(sourceFile));
        Assert.True(File.Exists(destFile));

        var updatedHeader = _logRepo.GetHeaderById(pendingOps[0].Header.Id);
        Assert.Equal("committed", updatedHeader?.Status);
    }

    [Fact]
    // Implements spec §4.4: Crash Recovery - Simulates mid-operation crash and rolls back completed entries
    public void CrashRecovery_SimulatedMidOperationCrash_Rollback()
    {
        var sourceFile1 = CreateTempFile("crash_rollback1.mp4");
        var sourceFile2 = CreateTempFile("crash_rollback2.mp4");
        var targetFolder = Path.Combine(_testDir, "CrashRollbackTarget");
        Directory.CreateDirectory(targetFolder);

        var destFile1 = Path.Combine(targetFolder, "crash_rollback1.mp4");
        var destFile2 = Path.Combine(targetFolder, "crash_rollback2.mp4");

        // Manually write a pending operation record where file 1 was already moved before crash
        File.Move(sourceFile1, destFile1);

        var record = new OperationLogRecord
        {
            Header = new OperationLogHeader
            {
                OperationType = "move",
                Timestamp = DateTime.UtcNow.ToString("o"),
                Status = "pending"
            },
            Entries = new List<OperationLogEntry>
            {
                new() { SourcePath = sourceFile1, DestPath = destFile1 },
                new() { SourcePath = sourceFile2, DestPath = destFile2 }
            }
        };

        var logId = _logRepo.CreateLog(record);

        var recoveryService = new CrashRecoveryService(_logRepo);
        var rollbackResult = recoveryService.RollbackOperation(logId);

        Assert.True(rollbackResult.IsSuccess);

        // File 1 moved back to source, File 2 source intact
        Assert.True(File.Exists(sourceFile1));
        Assert.True(File.Exists(sourceFile2));
        Assert.False(File.Exists(destFile1));

        var updatedHeader = _logRepo.GetHeaderById(logId);
        Assert.Equal("reverted", updatedHeader?.Status);
    }

    [Fact]
    // Implements spec §4.4: Crash Recovery - Discards pending operation log status without modifying disk files
    public void CrashRecovery_DiscardPendingOperation()
    {
        var record = new OperationLogRecord
        {
            Header = new OperationLogHeader
            {
                OperationType = "move",
                Timestamp = DateTime.UtcNow.ToString("o"),
                Status = "pending"
            },
            Entries = new List<OperationLogEntry>()
        };

        var logId = _logRepo.CreateLog(record);
        Assert.True(_logRepo.UpdateStatus(logId, "discarded"));

        var updatedHeader = _logRepo.GetHeaderById(logId);
        Assert.Equal("discarded", updatedHeader?.Status);

        var pendingOps = new CrashRecoveryService(_logRepo).GetPendingOperations();
        Assert.Empty(pendingOps);
    }

    [Fact]
    // Implements spec §4.6: Rename Command - Migrates cache entries (thumbnail & scrub strip) and disk files on execute and undo
    public void RenameCommand_WithCacheMigration_And_Undo()
    {
        var thumbRepo = new ThumbnailCacheRepository(_connectionFactory);
        var scrubRepo = new ScrubStripRepository(_connectionFactory);
        var cacheDir = Path.Combine(_testDir, "cache");
        var cacheManager = new VideoSorter.Media.MediaCacheManager(thumbRepo, scrubRepo, cacheDir);

        var sourceFile = CreateTempFile("cache_video.mp4");
        var dateMod = "2026-08-08T12:00:00Z";
        long sizeBytes = 1024;

        var sfId = _sourceFolderRepo.Add(new SourceFolder { Path = _testDir, AddedDate = dateMod });
        var vid = _videoRepo.Add(new Video
        {
            Path = sourceFile,
            Filename = "cache_video.mp4",
            SizeBytes = sizeBytes,
            DateModified = dateMod,
            DateCreated = dateMod,
            Status = "ok",
            SourceFolderId = sfId
        });

        // Generate old cache key and populate disk assets + DB entries
        string oldKey = VideoSorter.Media.MediaCacheManager.GenerateCacheKey(sourceFile, dateMod, sizeBytes);
        string oldThumbPath = cacheManager.GetThumbnailPath(oldKey);
        File.WriteAllText(oldThumbPath, "dummy thumb webp");
        cacheManager.SaveThumbnailMetadata(oldKey, sourceFile, sizeBytes);

        string oldScrubDir = cacheManager.GetScrubStripDirectory(oldKey);
        File.WriteAllText(Path.Combine(oldScrubDir, "frame_0.webp"), "dummy frame webp");
        cacheManager.SaveScrubStripMetadata(oldKey, sourceFile, 1, sizeBytes);

        Assert.NotNull(thumbRepo.GetByKey(oldKey));
        Assert.NotNull(scrubRepo.GetByKey(oldKey));
        Assert.True(File.Exists(oldThumbPath));

        // Rename file
        string newName = "cache_video_renamed.mp4";
        string destFile = Path.Combine(_testDir, newName);
        var command = new RenameCommand(
            _logRepo,
            sourceFile,
            newName,
            vid,
            _videoRepo,
            onMigrateCache: (src, dest, dm, sz) => cacheManager.MigrateCache(src, dest, dm, sz));

        var result = command.Execute();
        Assert.True(result.IsSuccess);
        Assert.True(File.Exists(destFile));
        Assert.False(File.Exists(sourceFile));

        // Check new cache key
        string newKey = VideoSorter.Media.MediaCacheManager.GenerateCacheKey(destFile, dateMod, sizeBytes);
        string newThumbPath = cacheManager.GetThumbnailPath(newKey);
        string newScrubDir = Path.Combine(cacheManager.ScrubStripsDirectory, newKey);

        Assert.Null(thumbRepo.GetByKey(oldKey));
        Assert.Null(scrubRepo.GetByKey(oldKey));
        Assert.NotNull(thumbRepo.GetByKey(newKey));
        Assert.NotNull(scrubRepo.GetByKey(newKey));
        Assert.True(File.Exists(newThumbPath));
        Assert.True(Directory.Exists(newScrubDir));

        // Undo rename
        var undoResult = command.Undo();
        Assert.True(undoResult.IsSuccess);
        Assert.True(File.Exists(sourceFile));
        Assert.False(File.Exists(destFile));

        Assert.NotNull(thumbRepo.GetByKey(oldKey));
        Assert.NotNull(scrubRepo.GetByKey(oldKey));
        Assert.Null(thumbRepo.GetByKey(newKey));
        Assert.Null(scrubRepo.GetByKey(newKey));
        Assert.True(File.Exists(oldThumbPath));
    }

    [Fact]
    // Implements spec §4.6: Delete Command - Recycle Bin deletes are excluded from app undo stack
    public void DeleteCommand_RecycleBin_ExcludedFromUndo()
    {
        var sourceFile = CreateTempFile("recycle_me.mp4");
        var targets = new List<(string SourcePath, long? VideoId)> { (sourceFile, null) };

        var command = new DeleteCommand(_logRepo, targets, isPermanent: false);
        var undoResult = command.Undo();

        Assert.False(undoResult.IsSuccess);
        Assert.Contains("excluded from the app's undo stack", undoResult.ErrorMessage);
    }

    [Fact]
    // Implements spec §4.6: Delete Command - Permanent Delete removes file from disk and DB record
    public void DeleteCommand_PermanentDelete_RemovesFileAndRecord()
    {
        var sourceFile = CreateTempFile("perm_delete.mp4");
        var sfId = _sourceFolderRepo.Add(new SourceFolder { Path = _testDir, AddedDate = DateTime.UtcNow.ToString("o") });
        var vid = _videoRepo.Add(new Video
        {
            Path = sourceFile,
            Filename = "perm_delete.mp4",
            SizeBytes = 100,
            DateModified = DateTime.UtcNow.ToString("o"),
            DateCreated = DateTime.UtcNow.ToString("o"),
            Status = "ok",
            SourceFolderId = sfId
        });

        var targets = new List<(string SourcePath, long? VideoId)> { (sourceFile, vid) };
        var command = new DeleteCommand(_logRepo, targets, isPermanent: true, videoRepo: _videoRepo);

        var result = command.Execute();
        Assert.True(result.IsSuccess);
        Assert.False(File.Exists(sourceFile));
        Assert.Null(_videoRepo.GetById(vid));
    }

    [Fact]
    public void ShellFileOperations_MultiFile_RecycleBin_DeletesAllFiles()
    {
        var f1 = CreateTempFile("recycle_multi1.mp4");
        var f2 = CreateTempFile("recycle_multi2.mp4");
        var f3 = CreateTempFile("recycle_multi3.mp4");

        Assert.True(File.Exists(f1));
        Assert.True(File.Exists(f2));
        Assert.True(File.Exists(f3));

        bool result = ShellFileOperations.SendToRecycleBin(new[] { f1, f2, f3 }, silent: true);

        Assert.True(result);
        Assert.False(File.Exists(f1));
        Assert.False(File.Exists(f2));
        Assert.False(File.Exists(f3));
    }

    private class FailingTagRepository : ITagRepository
    {
        private readonly ITagRepository _inner;
        private readonly long _failVideoId;

        public FailingTagRepository(ITagRepository inner, long failVideoId)
        {
            _inner = inner;
            _failVideoId = failVideoId;
        }

        public long AddTag(Tag tag) => _inner.AddTag(tag);
        public Tag? GetTagById(long id) => _inner.GetTagById(id);
        public Tag? GetTagByName(string name) => _inner.GetTagByName(name);
        public IEnumerable<Tag> GetAllTags() => _inner.GetAllTags();
        public bool UpdateTag(Tag tag) => _inner.UpdateTag(tag);
        public bool DeleteTag(long id) => _inner.DeleteTag(id);
        public bool AddTagToVideo(long videoId, long tagId)
        {
            if (videoId == _failVideoId) throw new InvalidOperationException($"Simulated failure for video #{videoId}");
            return _inner.AddTagToVideo(videoId, tagId);
        }
        public bool RemoveTagFromVideo(long videoId, long tagId)
        {
            if (videoId == _failVideoId) throw new InvalidOperationException($"Simulated failure for video #{videoId}");
            return _inner.RemoveTagFromVideo(videoId, tagId);
        }
        public void AddTagsToVideos(IEnumerable<long> videoIds, long tagId)
        {
            foreach (var vid in videoIds) AddTagToVideo(vid, tagId);
        }
        public void RemoveTagsFromVideos(IEnumerable<long> videoIds, long tagId)
        {
            foreach (var vid in videoIds) RemoveTagFromVideo(vid, tagId);
        }
        public IEnumerable<Tag> GetTagsForVideo(long videoId) => _inner.GetTagsForVideo(videoId);
        public IDictionary<long, List<Tag>> GetTagsForVideos(IEnumerable<long> videoIds) => _inner.GetTagsForVideos(videoIds);
        public IEnumerable<long> GetVideoIdsForTag(long tagId) => _inner.GetVideoIdsForTag(tagId);
    }

    [Fact]
    public void TagCommand_PartialFailure_OperationJournalRecordsPerFileOutcomes()
    {
        var sfId = _sourceFolderRepo.Add(new SourceFolder { Path = _testDir, AddedDate = DateTime.UtcNow.ToString("o") });

        var v1 = _videoRepo.Add(new Video { Path = Path.Combine(_testDir, "t1.mp4"), Filename = "t1.mp4", SizeBytes = 100, DateModified = DateTime.UtcNow.ToString("o"), DateCreated = DateTime.UtcNow.ToString("o"), Status = "ok", SourceFolderId = sfId });
        var v2 = _videoRepo.Add(new Video { Path = Path.Combine(_testDir, "t2.mp4"), Filename = "t2.mp4", SizeBytes = 100, DateModified = DateTime.UtcNow.ToString("o"), DateCreated = DateTime.UtcNow.ToString("o"), Status = "ok", SourceFolderId = sfId });
        var v3 = _videoRepo.Add(new Video { Path = Path.Combine(_testDir, "t3.mp4"), Filename = "t3.mp4", SizeBytes = 100, DateModified = DateTime.UtcNow.ToString("o"), DateCreated = DateTime.UtcNow.ToString("o"), Status = "ok", SourceFolderId = sfId });
        var v4 = _videoRepo.Add(new Video { Path = Path.Combine(_testDir, "t4.mp4"), Filename = "t4.mp4", SizeBytes = 100, DateModified = DateTime.UtcNow.ToString("o"), DateCreated = DateTime.UtcNow.ToString("o"), Status = "ok", SourceFolderId = sfId });
        var v5 = _videoRepo.Add(new Video { Path = Path.Combine(_testDir, "t5.mp4"), Filename = "t5.mp4", SizeBytes = 100, DateModified = DateTime.UtcNow.ToString("o"), DateCreated = DateTime.UtcNow.ToString("o"), Status = "ok", SourceFolderId = sfId });

        var tagId = _tagRepo.AddTag(new Tag { Name = "JournalTestTag", Color = "#123456" });

        var targets = new List<(long VideoId, string SourcePath)>
        {
            (v1, "t1.mp4"),
            (v2, "t2.mp4"),
            (v3, "t3.mp4"),
            (v4, "t4.mp4"),
            (v5, "t5.mp4")
        };

        var failingRepo = new FailingTagRepository(_tagRepo, v5);
        var command = new TagCommand(_logRepo, failingRepo, targets, tagId, isApplying: true);
        var result = command.Execute();

        Assert.True(result.IsSuccess); // Partial success (succeeded > 0)
        Assert.Equal(4, result.SucceededCount);
        Assert.Equal(1, result.FailedCount);

        var logRecord = _logRepo.GetRecordById(command.LogId!.Value);
        Assert.NotNull(logRecord);
        Assert.Equal("partially_committed", logRecord.Header.Status);
        Assert.Equal(5, logRecord.Entries.Count);

        var committedEntries = logRecord.Entries.Where(e => e.Status == "committed").ToList();
        var failedEntries = logRecord.Entries.Where(e => e.Status == "failed").ToList();

        Assert.Equal(4, committedEntries.Count);
        Assert.Single(failedEntries);
        Assert.Equal(v5, failedEntries[0].VideoId);
    }

    [Fact]
    // Implements regression test: Deleting a video removes its cache files from disk immediately
    public void DeleteCommand_RemovesCacheFilesFromDiskImmediately()
    {
        var tempCacheDir = Path.Combine(Path.GetTempPath(), $"delete_cache_test_{Guid.NewGuid()}");
        var thumbsDir = Path.Combine(tempCacheDir, "thumbnails");
        var scrubDir = Path.Combine(tempCacheDir, "scrubstrips");
        Directory.CreateDirectory(thumbsDir);
        Directory.CreateDirectory(scrubDir);

        var sourceFile = CreateTempFile("delete_cache_video.mp4");
        var sfId = _sourceFolderRepo.Add(new SourceFolder { Path = _testDir, AddedDate = DateTime.UtcNow.ToString("o") });

        string mtime = DateTime.UtcNow.ToString("o");
        long size = 100;
        var vid = _videoRepo.Add(new Video
        {
            Path = sourceFile,
            Filename = "delete_cache_video.mp4",
            SizeBytes = size,
            DateModified = mtime,
            DateCreated = mtime,
            Status = "ok",
            SourceFolderId = sfId
        });

        // Compute cache key using SHA256 helper matching MediaCacheManager
        string rawKey = $"{sourceFile.ToLowerInvariant()}|{mtime}|{size}";
        byte[] hashBytes = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(rawKey));
        string cacheKey = Convert.ToHexString(hashBytes).ToLowerInvariant()[..16];

        string thumbFile = Path.Combine(thumbsDir, $"{cacheKey}.webp");
        string scrubStripFolder = Path.Combine(scrubDir, cacheKey);
        File.WriteAllBytes(thumbFile, new byte[256]);
        Directory.CreateDirectory(scrubStripFolder);
        File.WriteAllBytes(Path.Combine(scrubStripFolder, "frame_00.webp"), new byte[256]);

        Assert.True(File.Exists(thumbFile));
        Assert.True(Directory.Exists(scrubStripFolder));

        var targets = new List<(string SourcePath, long? VideoId)> { (sourceFile, vid) };
        var command = new DeleteCommand(_logRepo, targets, isPermanent: true, videoRepo: _videoRepo, cacheBaseDir: tempCacheDir);
        var result = command.Execute();

        Assert.True(result.IsSuccess);
        Assert.False(File.Exists(sourceFile));
        Assert.Null(_videoRepo.GetById(vid));

        // Verify cache files are removed from disk immediately
        Assert.False(File.Exists(thumbFile));
        Assert.False(Directory.Exists(scrubStripFolder));

        if (Directory.Exists(tempCacheDir))
        {
            try { Directory.Delete(tempCacheDir, true); } catch { }
        }
    }

    [Fact]
    // Implements spec §4.4: Cache Migration - MoveCommand invokes cache migration on execute and undo
    public void MoveCommand_MigratesCache_OnExecuteAndUndo()
    {
        var sfId = _sourceFolderRepo.Add(new SourceFolder { Path = _testDir, AddedDate = DateTime.UtcNow.ToString("o") });
        string sourcePath = Path.Combine(_testDir, "cache_move_vid.mp4");
        string targetFolder = Path.Combine(_testDir, "TargetSub");
        string destPath = Path.Combine(targetFolder, "cache_move_vid.mp4");
        Directory.CreateDirectory(targetFolder);
        File.WriteAllText(sourcePath, "video data");

        var vid = _videoRepo.Add(new Video
        {
            Path = sourcePath,
            Filename = "cache_move_vid.mp4",
            SizeBytes = 10,
            DateModified = DateTime.UtcNow.ToString("o"),
            DateCreated = DateTime.UtcNow.ToString("o"),
            Status = "ok",
            SourceFolderId = sfId
        });

        var migrations = new List<(string OldPath, string NewPath)>();
        var mappings = new List<(string SourcePath, string DestPath, long? VideoId)>
        {
            (sourcePath, destPath, vid)
        };

        var command = new MoveCommand(
            _logRepo,
            mappings,
            targetFolder,
            _videoRepo,
            onMigrateCache: (oldP, newP, dm, sz) => migrations.Add((oldP, newP)));

        var result = command.Execute();
        Assert.True(result.IsSuccess);
        Assert.Single(migrations);
        Assert.Equal(sourcePath, migrations[0].OldPath);
        Assert.Equal(destPath, migrations[0].NewPath);

        // Undo
        var undoResult = command.Undo();
        Assert.True(undoResult.IsSuccess);
        Assert.Equal(2, migrations.Count);
        Assert.Equal(destPath, migrations[1].OldPath);
        Assert.Equal(sourcePath, migrations[1].NewPath);
    }
}
