using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using VideoSorter.Core.Commands;
using VideoSorter.Core.Models;
using VideoSorter.Core.Repositories;
using VideoSorter.Core.Services;
using VideoSorter.Data;
using VideoSorter.Data.Repositories;
using Xunit;

namespace VideoSorter.Tests;

// Implements spec §4.4 & Phase 12 Gate Verification: Bulk move of 200 fixture files, transfer queue progress, conflict handling, single undo entry
public class SortingIntegrationTests : IDisposable
{
    private readonly string _dbPath;
    private readonly DatabaseConnectionFactory _connectionFactory;
    private readonly OperationLogRepository _logRepo;
    private readonly VideoRepository _videoRepo;
    private readonly SourceFolderRepository _sourceFolderRepo;
    private readonly SettingsRepository _settingsRepo;
    private readonly string _testDir;
    private readonly string _sourceDir;
    private readonly string _targetDir;

    public SortingIntegrationTests()
    {
        _dbPath = Path.Combine(Path.GetTempPath(), $"videosorter_sort_test_{Guid.NewGuid()}.db");
        _connectionFactory = new DatabaseConnectionFactory(_dbPath);
        var runner = new MigrationRunner(_connectionFactory);
        runner.EnsureMigrated();

        _logRepo = new OperationLogRepository(_connectionFactory);
        _videoRepo = new VideoRepository(_connectionFactory);
        _sourceFolderRepo = new SourceFolderRepository(_connectionFactory);
        _settingsRepo = new SettingsRepository(_connectionFactory);

        _testDir = Path.Combine(Path.GetTempPath(), $"videosorter_sort_files_{Guid.NewGuid()}");
        _sourceDir = Path.Combine(_testDir, "SourceFolder");
        _targetDir = Path.Combine(_testDir, "TargetFolder");

        Directory.CreateDirectory(_sourceDir);
        Directory.CreateDirectory(_targetDir);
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

    [Fact]
    // Implements spec §4.4 & Phase 12 Gate: Verification of a bulk move of 200 fixture files: single undo entry, progress via transfer queue, conflict handling
    public async Task BulkMove_200Files_SingleUndoEntry_ProgressReporting_AndConflictHandling()
    {
        var sfId = _sourceFolderRepo.Add(new SourceFolder { Path = _sourceDir, AddedDate = DateTime.UtcNow.ToString("o") });

        int fileCount = 200;
        var items = new List<(string SourcePath, long? VideoId)>();
        byte[] content = new byte[512]; // 512 bytes per dummy fixture file

        for (int i = 1; i <= fileCount; i++)
        {
            string fileName = $"fixture_video_{i:D4}.mp4";
            string srcPath = Path.Combine(_sourceDir, fileName);
            File.WriteAllBytes(srcPath, content);

            long vid = _videoRepo.Add(new Video
            {
                Path = srcPath,
                Filename = fileName,
                SizeBytes = content.Length,
                DateModified = DateTime.UtcNow.ToString("o"),
                DateCreated = DateTime.UtcNow.ToString("o"),
                Status = "ok",
                SourceFolderId = sfId
            });

            items.Add((srcPath, vid));
        }

        // Create 10 conflicting files in the target directory to exercise conflict handling
        for (int i = 1; i <= 10; i++)
        {
            string conflictName = $"fixture_video_{i:D4}.mp4";
            string destConflictPath = Path.Combine(_targetDir, conflictName);
            File.WriteAllText(destConflictPath, "existing target file content");
        }

        // Resolve conflicts: Overwrite all conflicting items with ApplyToAll option
        int promptCalls = 0;
        var plan = await ConflictResolver.ResolvePlanAsync(
            items,
            _targetDir,
            promptUserCallback: _ =>
            {
                promptCalls++;
                return Task.FromResult(new ConflictResolution(ConflictDecision.Overwrite, ApplyToAll: true));
            });

        var mappings = plan.Mappings;

        Assert.Equal(1, promptCalls); // Only prompted ONCE for conflicts due to ApplyToAll
        Assert.Equal(200, mappings.Count);

        // Exactly the 10 pre-existing target files were approved for overwrite; the other 190
        // destinations were free and must not carry an overwrite authorisation. Spec §4.4.
        Assert.Equal(10, plan.OverwriteApprovedDestinations.Count);

        // Track transfer queue progress
        var progressReports = new List<TransferProgressReport>();
        var progress = new Progress<TransferProgressReport>(r => progressReports.Add(r));

        // Create and execute MoveCommand for the entire batch as ONE operation. The approvals travel
        // with the mappings: without them the command refuses the 10 occupied destinations rather
        // than clobbering files the user was never asked about. Spec §4.4.
        var command = new MoveCommand(
            _logRepo,
            mappings,
            _targetDir,
            _videoRepo,
            overwriteApprovedDestinations: plan.OverwriteApprovedDestinations);
        var result = await command.ExecuteAsync(progress, CancellationToken.None);

        // Verification 1: Command execution result
        Assert.True(result.IsSuccess);
        Assert.Equal(200, result.SucceededCount);

        // Verification 2: Single operation log entry created for the entire batch
        Assert.NotNull(command.LogId);
        var logRecord = _logRepo.GetRecordById(command.LogId.Value);
        Assert.NotNull(logRecord);
        Assert.Equal("committed", logRecord.Header.Status);
        Assert.Equal(200, logRecord.Entries.Count);

        // Verification 3: Filesystem state post-move
        Assert.Equal(200, Directory.GetFiles(_targetDir, "*.mp4").Length);
        Assert.Empty(Directory.GetFiles(_sourceDir, "*.mp4"));

        // Verification 4: Progress reporting via transfer queue
        Assert.NotEmpty(progressReports);
        var lastReport = progressReports.Last();
        Assert.True(lastReport.IsCompleted);

        // Verification 5: Single undo entry reverses the entire bulk move atomically
        var undoResult = command.Undo();
        Assert.True(undoResult.IsSuccess);
        Assert.Equal(200, undoResult.SucceededCount);

        var undoLog = _logRepo.GetRecordById(command.LogId.Value);
        Assert.Equal("reverted", undoLog?.Header.Status);

        Assert.Equal(200, Directory.GetFiles(_sourceDir, "*.mp4").Length);
        Assert.Empty(Directory.GetFiles(_targetDir, "*.mp4"));
    }

    [Fact]
    // Implements spec §4.4: Filename conflicts - A destination occupied after conflict resolution is
    // refused, not clobbered. The command used to pass overwrite: true unconditionally, so a file
    // that appeared at the destination between resolution and execution was destroyed silently.
    public async Task Move_DestinationOccupiedWithoutApproval_RefusesRatherThanOverwriting()
    {
        var sfId = _sourceFolderRepo.Add(new SourceFolder { Path = _sourceDir, AddedDate = DateTime.UtcNow.ToString("o") });

        string sourcePath = Path.Combine(_sourceDir, "clip.mp4");
        File.WriteAllText(sourcePath, "source content");

        long videoId = _videoRepo.Add(new Video
        {
            Path = sourcePath,
            Filename = "clip.mp4",
            SizeBytes = new FileInfo(sourcePath).Length,
            DateModified = DateTime.UtcNow.ToString("o"),
            DateCreated = DateTime.UtcNow.ToString("o"),
            Status = "ok",
            SourceFolderId = sfId
        });

        // Conflicts resolve against an empty target, so nothing is approved for overwrite.
        var plan = await ConflictResolver.ResolvePlanAsync(
            new[] { (sourcePath, (long?)videoId) },
            _targetDir);

        Assert.Single(plan.Mappings);
        Assert.Empty(plan.OverwriteApprovedDestinations);

        // Someone else claims the destination before the command runs.
        string destPath = Path.Combine(_targetDir, "clip.mp4");
        File.WriteAllText(destPath, "PRE-EXISTING CONTENT THAT MUST SURVIVE");

        var command = new MoveCommand(
            _logRepo,
            plan.Mappings,
            _targetDir,
            _videoRepo,
            overwriteApprovedDestinations: plan.OverwriteApprovedDestinations);

        var result = await command.ExecuteAsync();

        Assert.False(result.IsSuccess);
        Assert.Equal(0, result.SucceededCount);

        // The bystander file is intact and the source was not consumed.
        Assert.Equal("PRE-EXISTING CONTENT THAT MUST SURVIVE", File.ReadAllText(destPath));
        Assert.True(File.Exists(sourcePath));

        // An all-failures run is journaled as failed, not as a user cancellation.
        var log = _logRepo.GetRecordById(command.LogId!.Value);
        Assert.Equal("failed", log?.Header.Status);
    }

    [Fact]
    // Implements spec §4.4: Filename conflicts - An explicitly approved destination is still replaced,
    // so the refusal above does not break the Overwrite decision the user actually made.
    public async Task Move_DestinationApprovedForOverwrite_ReplacesTarget()
    {
        var sfId = _sourceFolderRepo.Add(new SourceFolder { Path = _sourceDir, AddedDate = DateTime.UtcNow.ToString("o") });

        string sourcePath = Path.Combine(_sourceDir, "clip.mp4");
        File.WriteAllText(sourcePath, "REPLACEMENT CONTENT");

        long videoId = _videoRepo.Add(new Video
        {
            Path = sourcePath,
            Filename = "clip.mp4",
            SizeBytes = new FileInfo(sourcePath).Length,
            DateModified = DateTime.UtcNow.ToString("o"),
            DateCreated = DateTime.UtcNow.ToString("o"),
            Status = "ok",
            SourceFolderId = sfId
        });

        string destPath = Path.Combine(_targetDir, "clip.mp4");
        File.WriteAllText(destPath, "old content");

        var plan = await ConflictResolver.ResolvePlanAsync(
            new[] { (sourcePath, (long?)videoId) },
            _targetDir,
            promptUserCallback: _ => Task.FromResult(new ConflictResolution(ConflictDecision.Overwrite, false)));

        Assert.Single(plan.OverwriteApprovedDestinations);

        var command = new MoveCommand(
            _logRepo,
            plan.Mappings,
            _targetDir,
            _videoRepo,
            overwriteApprovedDestinations: plan.OverwriteApprovedDestinations);

        var result = await command.ExecuteAsync();

        Assert.True(result.IsSuccess);
        Assert.Equal("REPLACEMENT CONTENT", File.ReadAllText(destPath));
        Assert.False(File.Exists(sourcePath));
    }

    [Fact]
    // Implements spec §4.4 & §4.6: Path Safety - Undo deletes a path read back out of the journal, so
    // a tampered entry pointing outside the operation's target folder must be refused rather than
    // driving a delete of an unrelated file.
    public async Task Undo_JournalEntryOutsideTargetFolder_IsRefused()
    {
        var sfId = _sourceFolderRepo.Add(new SourceFolder { Path = _sourceDir, AddedDate = DateTime.UtcNow.ToString("o") });

        string sourcePath = Path.Combine(_sourceDir, "clip.mp4");
        File.WriteAllText(sourcePath, "content");

        long videoId = _videoRepo.Add(new Video
        {
            Path = sourcePath,
            Filename = "clip.mp4",
            SizeBytes = new FileInfo(sourcePath).Length,
            DateModified = DateTime.UtcNow.ToString("o"),
            DateCreated = DateTime.UtcNow.ToString("o"),
            Status = "ok",
            SourceFolderId = sfId
        });

        var mappings = new[] { (sourcePath, Path.Combine(_targetDir, "clip.mp4"), (long?)videoId) };
        var command = new MoveCommand(_logRepo, mappings, _targetDir, _videoRepo);
        var result = await command.ExecuteAsync();
        Assert.True(result.IsSuccess);

        // A file that has nothing to do with this operation, outside the target folder.
        string bystander = Path.Combine(_testDir, "unrelated.mp4");
        File.WriteAllText(bystander, "MUST NOT BE DELETED");

        // Rewrite the journal's destination to point at it, as a corrupted or tampered row would.
        using (var connection = _connectionFactory.CreateConnection())
        {
            using var cmd = connection.CreateCommand();
            cmd.CommandText = "UPDATE OperationLogEntries SET dest_path = $dest WHERE operation_log_id = $id;";
            var destParam = cmd.CreateParameter();
            destParam.ParameterName = "$dest";
            destParam.Value = bystander;
            cmd.Parameters.Add(destParam);
            var idParam = cmd.CreateParameter();
            idParam.ParameterName = "$id";
            idParam.Value = command.LogId!.Value;
            cmd.Parameters.Add(idParam);
            cmd.ExecuteNonQuery();
        }

        var undoResult = command.Undo();

        Assert.Equal(0, undoResult.SucceededCount);
        Assert.True(File.Exists(bystander));
        Assert.Equal("MUST NOT BE DELETED", File.ReadAllText(bystander));
    }

    [Fact]
    // Implements spec §4.11: Settings Repository - Default move operation vs copy fallback
    public void SettingsRepository_GetAndSet_PersistsCorrectly()
    {
        string defaultOp = _settingsRepo.GetSetting("DefaultFileOperation", "move");
        Assert.Equal("move", defaultOp);

        _settingsRepo.SetSetting("DefaultFileOperation", "copy");
        string updatedOp = _settingsRepo.GetSetting("DefaultFileOperation", "move");
        Assert.Equal("copy", updatedOp);
    }
}
