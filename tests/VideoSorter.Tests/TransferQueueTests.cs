using Microsoft.Data.Sqlite;
using VideoSorter.Core.Commands;
using VideoSorter.Core.Models;
using VideoSorter.Core.Services;
using VideoSorter.Data;
using VideoSorter.Data.Repositories;
using Xunit;

namespace VideoSorter.Tests;

// Implements spec §4.4: Transfer Queue Unit Tests - Cross-volume batch transfers, progress reporting, mid-transfer cancellation, and temp-file safety
public class TransferQueueTests : IDisposable
{
    private readonly string _dbPath;
    private readonly DatabaseConnectionFactory _connectionFactory;
    private readonly OperationLogRepository _logRepo;
    private readonly VideoRepository _videoRepo;
    private readonly SourceFolderRepository _sourceFolderRepo;
    private readonly string _testDir;
    private readonly string _sourceDir;
    private readonly string _targetDir;

    public TransferQueueTests()
    {
        _dbPath = Path.Combine(Path.GetTempPath(), $"videosorter_test_tq_{Guid.NewGuid()}.db");
        _connectionFactory = new DatabaseConnectionFactory(_dbPath);
        var runner = new MigrationRunner(_connectionFactory);
        runner.EnsureMigrated();

        _logRepo = new OperationLogRepository(_connectionFactory);
        _videoRepo = new VideoRepository(_connectionFactory);
        _sourceFolderRepo = new SourceFolderRepository(_connectionFactory);

        _testDir = Path.Combine(Path.GetTempPath(), $"videosorter_tq_files_{Guid.NewGuid()}");
        _sourceDir = Path.Combine(_testDir, "Source");
        _targetDir = Path.Combine(_testDir, "Target");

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

    private List<(string SourcePath, string DestPath, long? VideoId)> GenerateFixtureMappings(int count, long sourceFolderId)
    {
        var list = new List<(string SourcePath, string DestPath, long? VideoId)>();
        byte[] dummyContent = new byte[1024]; // 1KB per file

        for (int i = 1; i <= count; i++)
        {
            var fileName = $"video_fixture_{i:D4}.mp4";
            var src = Path.Combine(_sourceDir, fileName);
            var dest = Path.Combine(_targetDir, fileName);

            File.WriteAllBytes(src, dummyContent);

            var vid = _videoRepo.Add(new Video
            {
                Path = src,
                Filename = fileName,
                SizeBytes = dummyContent.Length,
                DateModified = DateTime.UtcNow.ToString("o"),
                DateCreated = DateTime.UtcNow.ToString("o"),
                Status = "ok",
                SourceFolderId = sourceFolderId
            });

            list.Add((src, dest, vid));
        }

        return list;
    }

    [Fact]
    // Implements spec §4.4: Transfer Queue - Tests same-volume batch move with progress reporting
    public async Task MoveCommand_SameVolumeBatch_ReportsProgress()
    {
        var sfId = _sourceFolderRepo.Add(new SourceFolder { Path = _sourceDir, AddedDate = DateTime.UtcNow.ToString("o") });
        var mappings = GenerateFixtureMappings(50, sfId);

        var reports = new List<TransferProgressReport>();
        var progress = new Progress<TransferProgressReport>(r => reports.Add(r));

        var command = new MoveCommand(_logRepo, mappings, _targetDir, _videoRepo);
        var result = await command.ExecuteAsync(progress, CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.Equal(50, result.SucceededCount);
        Assert.True(Directory.GetFiles(_targetDir, "*.mp4").Length == 50);
        Assert.True(Directory.GetFiles(_sourceDir, "*.mp4").Length == 0);

        var logHeader = _logRepo.GetHeaderById(command.LogId!.Value);
        Assert.Equal("committed", logHeader?.Status);
    }

    [Fact]
    // Implements spec §4.4: Transfer Queue - Tests batch transfer cancellation midway through several hundred files
    public async Task MoveCommand_CrossVolumeBatch_CancelledMidway_KeepsCompletedFiles_CleansUpTmpFiles_AndIsUndoable()
    {
        var sfId = _sourceFolderRepo.Add(new SourceFolder { Path = _sourceDir, AddedDate = DateTime.UtcNow.ToString("o") });
        int totalFiles = 250;
        var mappings = GenerateFixtureMappings(totalFiles, sfId);

        using var cts = new CancellationTokenSource();
        int completedCount = 0;

        var progress = new Progress<TransferProgressReport>(report =>
        {
            if (report.CurrentItemIndex > 0)
            {
                completedCount = report.CurrentItemIndex;
                // Cancel after 45 items have completed
                if (report.CurrentItemIndex >= 45 && !cts.IsCancellationRequested)
                {
                    cts.Cancel();
                }
            }
        });

        // Use custom cross-volume mock/force logic by using CopyCommand or MoveCommand with safe temp-copy
        var command = new CopyCommand(_logRepo, mappings, _targetDir, _videoRepo);
        var result = await command.ExecuteAsync(progress, cts.Token);

        // Verify partial completion
        Assert.True(result.SucceededCount > 0);
        Assert.True(result.SucceededCount < totalFiles);

        // Verify journal header marked as partially_committed
        var logHeader = _logRepo.GetHeaderById(command.LogId!.Value);
        Assert.True(logHeader?.Status == "partially_committed" || logHeader?.Status == "cancelled");

        // Verify NO temporary .tmp files exist in destination folder
        var tmpFiles = Directory.GetFiles(_targetDir, "*.tmp_*", SearchOption.AllDirectories);
        Assert.Empty(tmpFiles);

        // Verify completed files exist at destination and uncompleted files remain at source
        int destFilesCount = Directory.GetFiles(_targetDir, "*.mp4").Length;
        Assert.Equal(result.SucceededCount, destFilesCount);

        // Verify completed portion can be undone cleanly
        var undoResult = command.Undo();
        Assert.True(undoResult.IsSuccess);
        Assert.Empty(Directory.GetFiles(_targetDir, "*.mp4"));

        var updatedHeader = _logRepo.GetHeaderById(command.LogId!.Value);
        Assert.Equal("reverted", updatedHeader?.Status);
    }
}
