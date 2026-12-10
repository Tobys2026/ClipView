using System;
using System.IO;
using System.Linq;
using VideoSorter.Core.Models;
using VideoSorter.Core.Repositories;
using VideoSorter.Data;
using VideoSorter.Data.Repositories;
using Xunit;

namespace VideoSorter.Tests;

// Implements spec §4.1, §4.12, §4.13: Unit tests for Problem Files panel data model & repository query integration
public class ProblemFilesTests : IDisposable
{
    private readonly string _testDbPath;
    private readonly DatabaseConnectionFactory _factory;

    public ProblemFilesTests()
    {
        _testDbPath = Path.Combine(Path.GetTempPath(), $"video_sorter_problem_test_{Guid.NewGuid():N}.db");
        _factory = new DatabaseConnectionFactory(_testDbPath);
        var migrationRunner = new MigrationRunner(_factory);
        migrationRunner.EnsureMigrated();
    }

    public void Dispose()
    {
        if (File.Exists(_testDbPath))
        {
            try { File.Delete(_testDbPath); } catch { }
        }
    }

    [Fact]
    public void ProblemFileItem_Initialization_SetsPropertiesCorrectly()
    {
        // Arrange & Act
        var item = new ProblemFileItem
        {
            Path = @"C:\Videos\corrupt.mp4",
            Filename = "corrupt.mp4",
            ProblemType = ProblemType.Corrupt,
            Details = "FFmpeg decode failed.",
            ActionableOptions = new() { "Verify external player playback." }
        };

        // Assert
        Assert.Equal(@"C:\Videos\corrupt.mp4", item.Path);
        Assert.Equal("corrupt.mp4", item.Filename);
        Assert.Equal(ProblemType.Corrupt, item.ProblemType);
        Assert.Equal("FFmpeg decode failed.", item.Details);
        Assert.Single(item.ActionableOptions);
    }

    [Fact]
    public void VideoRepository_GetByStatus_ReturnsCorruptAndPermissionDeniedFiles()
    {
        // Arrange
        var videoRepo = new VideoRepository(_factory);
        var sourceRepo = new SourceFolderRepository(_factory);

        long folderId = sourceRepo.Add(new SourceFolder
        {
            Path = @"C:\TestFolder",
            AddedDate = DateTime.UtcNow.ToString("o")
        });

        var corruptVideo = new Video
        {
            Path = @"C:\TestFolder\corrupt.mp4",
            Filename = "corrupt.mp4",
            SizeBytes = 1024,
            DateModified = DateTime.UtcNow.ToString("o"),
            DateCreated = DateTime.UtcNow.ToString("o"),
            Status = VideoStatus.Corrupt,
            SourceFolderId = folderId
        };

        var permDeniedVideo = new Video
        {
            Path = @"C:\TestFolder\restricted.mp4",
            Filename = "restricted.mp4",
            SizeBytes = 2048,
            DateModified = DateTime.UtcNow.ToString("o"),
            DateCreated = DateTime.UtcNow.ToString("o"),
            Status = VideoStatus.PermissionDenied,
            SourceFolderId = folderId
        };

        videoRepo.Add(corruptVideo);
        videoRepo.Add(permDeniedVideo);

        // Act
        var corruptList = videoRepo.GetByStatus(VideoStatus.Corrupt).ToList();
        var permList = videoRepo.GetByStatus(VideoStatus.PermissionDenied).ToList();

        // Assert
        Assert.Single(corruptList);
        Assert.Equal(@"C:\TestFolder\corrupt.mp4", corruptList[0].Path);

        Assert.Single(permList);
        Assert.Equal(@"C:\TestFolder\restricted.mp4", permList[0].Path);
    }
}
