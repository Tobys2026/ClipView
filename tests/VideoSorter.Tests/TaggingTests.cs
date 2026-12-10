using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using VideoSorter.Core.Commands;
using VideoSorter.Core.Models;
using VideoSorter.Data;
using VideoSorter.Data.Repositories;
using Xunit;

namespace VideoSorter.Tests;

// Implements spec §4.7 & Phase 18 Gate: Unit & Integration tests for tagging system
public class TaggingTests : IDisposable
{
    private readonly string _tempDbPath;
    private readonly DatabaseConnectionFactory _connectionFactory;
    private readonly TagRepository _tagRepo;
    private readonly VideoRepository _videoRepo;
    private readonly SourceFolderRepository _folderRepo;
    private readonly OperationLogRepository _logRepo;

    public TaggingTests()
    {
        _tempDbPath = Path.Combine(Path.GetTempPath(), $"video_sorter_tagging_test_{Guid.NewGuid():N}.db");
        _connectionFactory = new DatabaseConnectionFactory(_tempDbPath);

        var migrationRunner = new MigrationRunner(_connectionFactory);
        migrationRunner.EnsureMigrated();

        _tagRepo = new TagRepository(_connectionFactory);
        _videoRepo = new VideoRepository(_connectionFactory);
        _folderRepo = new SourceFolderRepository(_connectionFactory);
        _logRepo = new OperationLogRepository(_connectionFactory);
    }

    public void Dispose()
    {
        if (File.Exists(_tempDbPath))
        {
            try { File.Delete(_tempDbPath); } catch { }
        }
    }

    [Fact]
    public void PresetTagsAndCustomTags_CreationAndQuerying_DistinguishedByIsPreset()
    {
        // 1. Verify preset tags exist from migration 004
        var allTags = _tagRepo.GetAllTags().ToList();
        Assert.NotEmpty(allTags);
        Assert.Contains(allTags, t => t.Name == "Red" && t.IsPreset);
        Assert.Contains(allTags, t => t.Name == "Blue" && t.IsPreset);

        // 2. Create custom free-text tag
        var customTag = new Tag
        {
            Name = "Vacation 2026",
            Color = "#007AFF",
            IsPreset = false
        };
        long customId = _tagRepo.AddTag(customTag);
        Assert.True(customId > 0);

        // 3. Query custom tag and verify uniform query
        var fetchedCustom = _tagRepo.GetTagById(customId);
        Assert.NotNull(fetchedCustom);
        Assert.Equal("Vacation 2026", fetchedCustom.Name);
        Assert.False(fetchedCustom.IsPreset);

        var updatedList = _tagRepo.GetAllTags().ToList();
        Assert.Contains(updatedList, t => t.Name == "Vacation 2026" && !t.IsPreset);
    }

    [Fact]
    public void GetTagsForVideos_BatchQuerying_ReturnsAllTagsPerVideo()
    {
        long folderId = _folderRepo.Add(new SourceFolder { Path = "C:\\TestVideos", AddedDate = DateTime.UtcNow.ToString("o") });

        var v1 = new Video { Path = "C:\\TestVideos\\v1.mp4", Filename = "v1.mp4", SizeBytes = 100, Status = VideoStatus.PendingProbe, SourceFolderId = folderId };
        var v2 = new Video { Path = "C:\\TestVideos\\v2.mp4", Filename = "v2.mp4", SizeBytes = 200, Status = VideoStatus.PendingProbe, SourceFolderId = folderId };
        long id1 = _videoRepo.Add(v1);
        long id2 = _videoRepo.Add(v2);

        var redTag = _tagRepo.GetTagByName("Red")!;
        var blueTag = _tagRepo.GetTagByName("Blue")!;

        _tagRepo.AddTagToVideo(id1, redTag.Id);
        _tagRepo.AddTagToVideo(id1, blueTag.Id);
        _tagRepo.AddTagToVideo(id2, blueTag.Id);

        var tagsDict = _tagRepo.GetTagsForVideos(new[] { id1, id2 });

        Assert.True(tagsDict.ContainsKey(id1));
        Assert.True(tagsDict.ContainsKey(id2));
        Assert.Equal(2, tagsDict[id1].Count);
        Assert.Single(tagsDict[id2]);
    }

    [Fact]
    public void VideoRepository_GetPagedSorted_WithTagFilter_ExtendsPhase6Filters()
    {
        long folderId = _folderRepo.Add(new SourceFolder { Path = "C:\\TestVideos", AddedDate = DateTime.UtcNow.ToString("o") });

        var v1 = new Video { Path = "C:\\TestVideos\\cat_video.mp4", Filename = "cat_video.mp4", SizeBytes = 100, DurationSeconds = 120, ResolutionWidth = 1920, ResolutionHeight = 1080, DateModified = DateTime.UtcNow.ToString("o"), Status = VideoStatus.PendingProbe, SourceFolderId = folderId };
        var v2 = new Video { Path = "C:\\TestVideos\\dog_video.mp4", Filename = "dog_video.mp4", SizeBytes = 200, DurationSeconds = 150, ResolutionWidth = 1920, ResolutionHeight = 1080, DateModified = DateTime.UtcNow.ToString("o"), Status = VideoStatus.PendingProbe, SourceFolderId = folderId };
        long id1 = _videoRepo.Add(v1);
        long id2 = _videoRepo.Add(v2);

        var greenTag = _tagRepo.GetTagByName("Green")!;
        _tagRepo.AddTagToVideo(id1, greenTag.Id);

        var filter = new VideoQueryFilter
        {
            TagId = greenTag.Id,
            DurationBucket = DurationBucketFilter.Min2To5,
            Resolution = ResolutionFilter.Res1080p
        };

        var (items, totalCount) = _videoRepo.GetPagedSorted(filter, VideoSortField.Name, SortDirection.Ascending, 0, 50);

        Assert.Equal(1, totalCount);
        var matched = Assert.Single(items);
        Assert.Equal("cat_video.mp4", matched.Filename);
    }

    [Fact]
    public void BulkTagging_MultiSelection_SingleJournalEntryAndUndo()
    {
        long folderId = _folderRepo.Add(new SourceFolder { Path = "C:\\TestVideos", AddedDate = DateTime.UtcNow.ToString("o") });

        var v1 = new Video { Path = "C:\\TestVideos\\b1.mp4", Filename = "b1.mp4", SizeBytes = 100, Status = VideoStatus.PendingProbe, SourceFolderId = folderId };
        var v2 = new Video { Path = "C:\\TestVideos\\b2.mp4", Filename = "b2.mp4", SizeBytes = 200, Status = VideoStatus.PendingProbe, SourceFolderId = folderId };
        long id1 = _videoRepo.Add(v1);
        long id2 = _videoRepo.Add(v2);

        var yellowTag = _tagRepo.GetTagByName("Yellow")!;

        var targets = new List<(long VideoId, string SourcePath)>
        {
            (id1, "C:\\TestVideos\\b1.mp4"),
            (id2, "C:\\TestVideos\\b2.mp4")
        };

        var command = new TagCommand(_logRepo, _tagRepo, targets, yellowTag.Id, isApplying: true);
        var result = command.Execute();

        Assert.True(result.IsSuccess);
        Assert.Equal(2, result.SucceededCount);
        Assert.NotNull(command.LogId);

        // Verify single journal log record created
        var logRecord = _logRepo.GetRecordById(command.LogId.Value);
        Assert.NotNull(logRecord);
        Assert.Equal("tag", logRecord.Header.OperationType);
        Assert.Equal(2, logRecord.Entries.Count);
        Assert.Equal("committed", logRecord.Header.Status);

        // Verify database state
        var v1Tags = _tagRepo.GetTagsForVideo(id1).ToList();
        var v2Tags = _tagRepo.GetTagsForVideo(id2).ToList();
        Assert.Single(v1Tags);
        Assert.Single(v2Tags);

        // Undo operation
        var undoResult = command.Undo();
        Assert.True(undoResult.IsSuccess);
        Assert.Equal(2, undoResult.SucceededCount);

        // Verify reverted state
        Assert.Empty(_tagRepo.GetTagsForVideo(id1));
        Assert.Empty(_tagRepo.GetTagsForVideo(id2));

        var updatedLog = _logRepo.GetRecordById(command.LogId.Value);
        Assert.Equal("reverted", updatedLog!.Header.Status);
    }

    [Fact]
    public void TagCommand_ReTagThenUndo_PreservesPreExistingTags()
    {
        long folderId = _folderRepo.Add(new SourceFolder { Path = "C:\\TestVideos", AddedDate = DateTime.UtcNow.ToString("o") });

        var v1 = new Video { Path = "C:\\TestVideos\\v1.mp4", Filename = "v1.mp4", SizeBytes = 100, Status = VideoStatus.PendingProbe, SourceFolderId = folderId };
        var v2 = new Video { Path = "C:\\TestVideos\\v2.mp4", Filename = "v2.mp4", SizeBytes = 200, Status = VideoStatus.PendingProbe, SourceFolderId = folderId };
        long id1 = _videoRepo.Add(v1);
        long id2 = _videoRepo.Add(v2);

        var yellowTag = _tagRepo.GetTagByName("Yellow")!;

        _tagRepo.AddTagToVideo(id1, yellowTag.Id);
        Assert.Single(_tagRepo.GetTagsForVideo(id1));

        var targets = new List<(long VideoId, string SourcePath)>
        {
            (id1, "C:\\TestVideos\\v1.mp4"),
            (id2, "C:\\TestVideos\\v2.mp4")
        };

        var command = new TagCommand(_logRepo, _tagRepo, targets, yellowTag.Id, isApplying: true);
        var result = command.Execute();

        Assert.True(result.IsSuccess);
        Assert.Equal(2, result.SucceededCount);
        Assert.Equal(0, result.FailedCount);

        Assert.Single(_tagRepo.GetTagsForVideo(id1));
        Assert.Single(_tagRepo.GetTagsForVideo(id2));

        var undoResult = command.Undo();
        Assert.True(undoResult.IsSuccess);

        var v1TagsAfterUndo = _tagRepo.GetTagsForVideo(id1).ToList();
        var v2TagsAfterUndo = _tagRepo.GetTagsForVideo(id2).ToList();

        Assert.Single(v1TagsAfterUndo);
        Assert.Equal(yellowTag.Id, v1TagsAfterUndo[0].Id);
        Assert.Empty(v2TagsAfterUndo);
    }
}
