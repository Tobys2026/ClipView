using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using VideoSorter.Core.Commands;
using VideoSorter.Core.Models;
using VideoSorter.Core.Services;
using VideoSorter.Data;
using VideoSorter.Data.Repositories;
using Xunit;

namespace VideoSorter.Tests;

// Implements spec §4.10: Undo/Redo Unit and Integration Tests
public class UndoRedoTests : IDisposable
{
    private readonly string _dbPath;
    private readonly DatabaseConnectionFactory _connectionFactory;
    private readonly OperationLogRepository _logRepo;
    private readonly VideoRepository _videoRepo;
    private readonly string _testDir;

    public UndoRedoTests()
    {
        _dbPath = Path.Combine(Path.GetTempPath(), $"videosorter_test_undoredo_{Guid.NewGuid()}.db");
        _connectionFactory = new DatabaseConnectionFactory(_dbPath);
        var runner = new MigrationRunner(_connectionFactory);
        runner.EnsureMigrated();

        _logRepo = new OperationLogRepository(_connectionFactory);
        _videoRepo = new VideoRepository(_connectionFactory);

        _testDir = Path.Combine(Path.GetTempPath(), $"videosorter_test_undoredo_files_{Guid.NewGuid()}");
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

    private string CreateTempFile(string fileName, string content = "test data")
    {
        var filePath = Path.Combine(_testDir, fileName);
        File.WriteAllText(filePath, content);
        return filePath;
    }

    [Fact]
    // Implements spec §4.10: Undo/Redo - Tests single operation undo and redo cycle with file state verification
    public async Task UndoService_SingleOperation_UndoAndRedo()
    {
        var undoService = new UndoService();
        var sourceFile = CreateTempFile("video1.mp4");
        var targetFolder = Path.Combine(_testDir, "Sorted");

        var mappings = new List<(string SourcePath, string DestPath, long? VideoId)>
        {
            (sourceFile, Path.Combine(targetFolder, "video1.mp4"), null)
        };

        var command = new MoveCommand(_logRepo, mappings, targetFolder);
        var execResult = command.Execute();
        Assert.True(execResult.IsSuccess);

        undoService.PushCommand(command);

        Assert.True(undoService.CanUndo);
        Assert.False(undoService.CanRedo);
        Assert.Equal(1, undoService.UndoCount);
        Assert.False(File.Exists(sourceFile));
        Assert.True(File.Exists(Path.Combine(targetFolder, "video1.mp4")));

        // Perform Undo
        var undoResult = await undoService.UndoAsync();
        Assert.True(undoResult.IsSuccess);
        Assert.False(undoService.CanUndo);
        Assert.True(undoService.CanRedo);
        Assert.True(File.Exists(sourceFile));
        Assert.False(File.Exists(Path.Combine(targetFolder, "video1.mp4")));

        // Perform Redo
        var redoResult = await undoService.RedoAsync();
        Assert.True(redoResult.IsSuccess);
        Assert.True(undoService.CanUndo);
        Assert.False(undoService.CanRedo);
        Assert.False(File.Exists(sourceFile));
        Assert.True(File.Exists(Path.Combine(targetFolder, "video1.mp4")));
    }

    [Fact]
    // Implements spec §4.10: Undo/Redo - Bulk operations appear as a single atomic undo entry
    public async Task UndoService_BulkOperation_AtomicSingleUndoEntry()
    {
        var undoService = new UndoService();
        var targetFolder = Path.Combine(_testDir, "BulkTarget");
        var mappings = new List<(string SourcePath, string DestPath, long? VideoId)>();

        for (int i = 1; i <= 5; i++)
        {
            var src = CreateTempFile($"bulk_{i}.mp4");
            mappings.Add((src, Path.Combine(targetFolder, $"bulk_{i}.mp4"), null));
        }

        var command = new MoveCommand(_logRepo, mappings, targetFolder);
        var execResult = command.Execute();
        Assert.True(execResult.IsSuccess);
        Assert.Equal(5, execResult.SucceededCount);

        undoService.PushCommand(command);

        // Bulk operation is 1 entry on undo stack
        Assert.Equal(1, undoService.UndoCount);

        // Single undo reverts all 5 files
        var undoResult = await undoService.UndoAsync();
        Assert.True(undoResult.IsSuccess);
        Assert.Equal(5, undoResult.SucceededCount);

        for (int i = 1; i <= 5; i++)
        {
            Assert.True(File.Exists(Path.Combine(_testDir, $"bulk_{i}.mp4")));
            Assert.False(File.Exists(Path.Combine(targetFolder, $"bulk_{i}.mp4")));
        }
    }

    [Fact]
    // Implements spec §4.10: Undo/Redo - New operation clears redo stack
    public async Task UndoService_NewOperation_ClearsRedoStack()
    {
        var undoService = new UndoService();
        var targetFolder = Path.Combine(_testDir, "Target");

        var file1 = CreateTempFile("test1.mp4");
        var cmd1 = new MoveCommand(_logRepo, new[] { (file1, Path.Combine(targetFolder, "test1.mp4"), (long?)null) }, targetFolder);
        cmd1.Execute();
        undoService.PushCommand(cmd1);

        // Undo cmd1 -> Redo stack has 1 item
        await undoService.UndoAsync();
        Assert.True(undoService.CanRedo);

        // Push new cmd2 -> Redo stack should be cleared
        var file2 = CreateTempFile("test2.mp4");
        var cmd2 = new MoveCommand(_logRepo, new[] { (file2, Path.Combine(targetFolder, "test2.mp4"), (long?)null) }, targetFolder);
        cmd2.Execute();
        undoService.PushCommand(cmd2);

        Assert.False(undoService.CanRedo);
        Assert.Equal(1, undoService.UndoCount);
    }

    [Fact]
    // Implements spec §4.10: Undo/Redo - Durable operation journal in SQLite updates status on Undo
    public async Task UndoService_DurableJournalStatusUpdatedOnUndo()
    {
        var undoService = new UndoService();
        var file = CreateTempFile("durable.mp4");
        var targetFolder = Path.Combine(_testDir, "DurableTarget");

        var cmd = new MoveCommand(_logRepo, new[] { (file, Path.Combine(targetFolder, "durable.mp4"), (long?)null) }, targetFolder);
        cmd.Execute();
        Assert.NotNull(cmd.LogId);

        var headerBefore = _logRepo.GetHeaderById(cmd.LogId.Value);
        Assert.Equal("committed", headerBefore?.Status);

        undoService.PushCommand(cmd);
        await undoService.UndoAsync();

        var headerAfter = _logRepo.GetHeaderById(cmd.LogId.Value);
        Assert.Equal("reverted", headerAfter?.Status);
    }
}
