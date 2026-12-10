using System.Data;
using Microsoft.Data.Sqlite;
using VideoSorter.Core.Models;
using VideoSorter.Data;
using VideoSorter.Data.Repositories;

namespace VideoSorter.Tests;

// Implements spec §3: Data Model - Repository CRUD Unit Tests
public class RepositoryTests : IDisposable
{
    private readonly string _dbPath;
    private readonly DatabaseConnectionFactory _connectionFactory;

    public RepositoryTests()
    {
        _dbPath = Path.Combine(Path.GetTempPath(), $"videosorter_test_repo_{Guid.NewGuid()}.db");
        _connectionFactory = new DatabaseConnectionFactory(_dbPath);
        var runner = new MigrationRunner(_connectionFactory);
        runner.EnsureMigrated();
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (File.Exists(_dbPath))
        {
            try { File.Delete(_dbPath); } catch { }
        }
    }

    [Fact]
    // Implements spec §3: Data Model - Tests SourceFolderRepository CRUD round-trip
    public void SourceFolderRepository_CRUD_RoundTrip()
    {
        var repo = new SourceFolderRepository(_connectionFactory);
        var folder = new SourceFolder
        {
            Path = @"C:\Videos\TestFolder",
            AddedDate = DateTime.UtcNow.ToString("o")
        };

        // Create
        var id = repo.Add(folder);
        Assert.True(id > 0);

        // Read by ID & Path
        var retrievedById = repo.GetById(id);
        Assert.NotNull(retrievedById);
        Assert.Equal(folder.Path, retrievedById.Path);

        var retrievedByPath = repo.GetByPath(folder.Path);
        Assert.NotNull(retrievedByPath);
        Assert.Equal(id, retrievedByPath.Id);

        // Read All
        var all = repo.GetAll().ToList();
        Assert.Single(all);

        // Delete
        var deleted = repo.Delete(id);
        Assert.True(deleted);
        Assert.Null(repo.GetById(id));
    }

    [Fact]
    // Implements spec §4.2: Browsing - Tests PinnedFolderRepository CRUD and ordering persistence
    public void PinnedFolderRepository_CRUD_And_Ordering_RoundTrip()
    {
        var repo = new PinnedFolderRepository(_connectionFactory);
        var folder1 = new PinnedFolder
        {
            Path = @"C:\Targets\Action",
            DisplayName = "Action",
            SortOrder = 0,
            AddedDate = DateTime.UtcNow.ToString("o")
        };
        var folder2 = new PinnedFolder
        {
            Path = @"C:\Targets\Comedy",
            DisplayName = "Comedy",
            SortOrder = 1,
            AddedDate = DateTime.UtcNow.ToString("o")
        };

        // Add
        var id1 = repo.Add(folder1);
        var id2 = repo.Add(folder2);
        Assert.True(id1 > 0);
        Assert.True(id2 > 0);

        // Get by Path and ID
        var retrieved1 = repo.GetByPath(folder1.Path);
        Assert.NotNull(retrieved1);
        Assert.Equal("Action", retrieved1.DisplayName);

        // GetAll - check default order
        var all = repo.GetAll().ToList();
        Assert.Equal(2, all.Count);
        Assert.Equal("Action", all[0].DisplayName);
        Assert.Equal("Comedy", all[1].DisplayName);

        // Update order (swap positions)
        all[0].SortOrder = 1;
        all[1].SortOrder = 0;
        repo.UpdateOrder(all);

        var reordered = repo.GetAll().ToList();
        Assert.Equal("Comedy", reordered[0].DisplayName);
        Assert.Equal("Action", reordered[1].DisplayName);

        // Delete
        Assert.True(repo.Delete(id1));
        var finalFolders = repo.GetAll().ToList();
        Assert.Single(finalFolders);
        Assert.Equal("Comedy", finalFolders[0].DisplayName);
    }

    [Fact]
    // Implements spec §3: Data Model - Tests VideoRepository CRUD round-trip
    public void VideoRepository_CRUD_RoundTrip()
    {
        var folderRepo = new SourceFolderRepository(_connectionFactory);
        var folderId = folderRepo.Add(new SourceFolder { Path = @"C:\Videos\Source1", AddedDate = DateTime.UtcNow.ToString("o") });

        var videoRepo = new VideoRepository(_connectionFactory);
        var video = new Video
        {
            Path = @"C:\Videos\Source1\clip.mp4",
            Filename = "clip.mp4",
            SizeBytes = 1048576,
            DateModified = DateTime.UtcNow.ToString("o"),
            DateCreated = DateTime.UtcNow.ToString("o"),
            DurationSeconds = 120.5,
            ResolutionWidth = 1920,
            ResolutionHeight = 1080,
            Codec = "h264",
            HashPartial = "hash123",
            HashFull = "hashfull123",
            Status = VideoStatus.PendingProbe,
            SourceFolderId = folderId
        };

        // Create
        var videoId = videoRepo.Add(video);
        Assert.True(videoId > 0);

        // Read
        var retrieved = videoRepo.GetById(videoId);
        Assert.NotNull(retrieved);
        Assert.Equal("clip.mp4", retrieved.Filename);
        Assert.Equal(VideoStatus.PendingProbe, retrieved.Status);
        Assert.Equal(1920, retrieved.ResolutionWidth);

        // Update
        retrieved.Status = VideoStatus.Ok;
        retrieved.DurationSeconds = 125.0;
        var updated = videoRepo.Update(retrieved);
        Assert.True(updated);

        var retrievedUpdated = videoRepo.GetById(videoId);
        Assert.NotNull(retrievedUpdated);
        Assert.Equal(VideoStatus.Ok, retrievedUpdated.Status);
        Assert.Equal(125.0, retrievedUpdated.DurationSeconds);

        // Get by status & source folder
        var byStatus = videoRepo.GetByStatus(VideoStatus.Ok);
        Assert.Single(byStatus);

        var byFolder = videoRepo.GetBySourceFolderId(folderId);
        Assert.Single(byFolder);

        // Delete
        var deleted = videoRepo.Delete(videoId);
        Assert.True(deleted);
        Assert.Null(videoRepo.GetById(videoId));
    }

    [Fact]
    // Implements spec §3: Data Model - Tests TagRepository and VideoTagRepository CRUD round-trip
    public void TagRepository_And_VideoTagRepository_CRUD_RoundTrip()
    {
        var folderRepo = new SourceFolderRepository(_connectionFactory);
        var folderId = folderRepo.Add(new SourceFolder { Path = @"C:\Videos\SourceTag", AddedDate = DateTime.UtcNow.ToString("o") });

        var videoRepo = new VideoRepository(_connectionFactory);
        var videoId = videoRepo.Add(new Video
        {
            Path = @"C:\Videos\SourceTag\clip.mp4",
            Filename = "clip.mp4",
            SizeBytes = 500,
            DateModified = DateTime.UtcNow.ToString("o"),
            DateCreated = DateTime.UtcNow.ToString("o"),
            Status = VideoStatus.Ok,
            SourceFolderId = folderId
        });

        var tagRepo = new TagRepository(_connectionFactory);
        var tag = new Tag { Name = "Action", Color = "#FF0000", IsPreset = true };

        // Create Tag
        var tagId = tagRepo.AddTag(tag);
        Assert.True(tagId > 0);

        var retrievedTag = tagRepo.GetTagById(tagId);
        Assert.NotNull(retrievedTag);
        Assert.Equal("Action", retrievedTag.Name);
        Assert.True(retrievedTag.IsPreset);

        // Add Tag to Video
        var linked = tagRepo.AddTagToVideo(videoId, tagId);
        Assert.True(linked);

        var videoTags = tagRepo.GetTagsForVideo(videoId).ToList();
        Assert.Single(videoTags);
        Assert.Equal("Action", videoTags[0].Name);

        var taggedVideoIds = tagRepo.GetVideoIdsForTag(tagId).ToList();
        Assert.Single(taggedVideoIds);
        Assert.Equal(videoId, taggedVideoIds[0]);

        // Unlink Tag
        var unlinked = tagRepo.RemoveTagFromVideo(videoId, tagId);
        Assert.True(unlinked);
        Assert.Empty(tagRepo.GetTagsForVideo(videoId));

        // Delete Tag
        var deleted = tagRepo.DeleteTag(tagId);
        Assert.True(deleted);
        Assert.Null(tagRepo.GetTagById(tagId));
    }

    [Fact]
    // Implements spec §3: Data Model - Tests ThumbnailCacheRepository CRUD round-trip
    public void ThumbnailCacheRepository_CRUD_RoundTrip()
    {
        var repo = new ThumbnailCacheRepository(_connectionFactory);
        var entry = new ThumbnailCacheEntry
        {
            CacheKey = "key_thumb_001",
            FilePath = @"C:\AppData\Cache\thumb1.webp",
            LastAccessed = DateTime.UtcNow.ToString("o"),
            SizeBytes = 4096
        };

        // Create / Upsert
        var upserted = repo.Upsert(entry);
        Assert.True(upserted);

        // Read
        var retrieved = repo.GetByKey("key_thumb_001");
        Assert.NotNull(retrieved);
        Assert.Equal(@"C:\AppData\Cache\thumb1.webp", retrieved.FilePath);

        // Update via Upsert
        entry.SizeBytes = 8192;
        repo.Upsert(entry);
        var updated = repo.GetByKey("key_thumb_001");
        Assert.NotNull(updated);
        Assert.Equal(8192, updated.SizeBytes);

        // Delete
        var deleted = repo.Delete("key_thumb_001");
        Assert.True(deleted);
        Assert.Null(repo.GetByKey("key_thumb_001"));
    }

    [Fact]
    // Implements spec §3: Data Model - Tests ScrubStripRepository CRUD round-trip
    public void ScrubStripRepository_CRUD_RoundTrip()
    {
        var repo = new ScrubStripRepository(_connectionFactory);
        var entry = new ScrubStripEntry
        {
            CacheKey = "key_scrub_001",
            FilePath = @"C:\AppData\Cache\scrub1.webp",
            FrameCount = 10,
            LastAccessed = DateTime.UtcNow.ToString("o"),
            SizeBytes = 16384
        };

        // Create / Upsert
        var upserted = repo.Upsert(entry);
        Assert.True(upserted);

        // Read
        var retrieved = repo.GetByKey("key_scrub_001");
        Assert.NotNull(retrieved);
        Assert.Equal(10, retrieved.FrameCount);

        // Delete
        var deleted = repo.Delete("key_scrub_001");
        Assert.True(deleted);
        Assert.Null(repo.GetByKey("key_scrub_001"));
    }

    [Fact]
    // Implements spec §3: Data Model - Tests OperationLogRepository CRUD round-trip
    public void OperationLogRepository_CRUD_RoundTrip()
    {
        var repo = new OperationLogRepository(_connectionFactory);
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
                new OperationLogEntry
                {
                    SourcePath = @"C:\Source\video1.mp4",
                    DestPath = @"C:\Target\video1.mp4"
                },
                new OperationLogEntry
                {
                    SourcePath = @"C:\Source\video2.mp4",
                    DestPath = @"C:\Target\video2.mp4"
                }
            }
        };

        // Create
        var logId = repo.CreateLog(record);
        Assert.True(logId > 0);

        // Read
        var retrievedRecord = repo.GetRecordById(logId);
        Assert.NotNull(retrievedRecord);
        Assert.Equal("move", retrievedRecord.Header.OperationType);
        Assert.Equal("pending", retrievedRecord.Header.Status);
        Assert.Equal(2, retrievedRecord.Entries.Count);
        Assert.Equal(@"C:\Source\video1.mp4", retrievedRecord.Entries[0].SourcePath);

        // Update status
        var updated = repo.UpdateStatus(logId, "committed");
        Assert.True(updated);

        var updatedHeader = repo.GetHeaderById(logId);
        Assert.NotNull(updatedHeader);
        Assert.Equal("committed", updatedHeader.Status);
    }

    [Fact]
    // Implements spec §4.2: Browsing - Tests VideoRepository GetPagedSorted pagination and sorting
    public void VideoRepository_GetPagedSorted_ReturnsCorrectPagesAndSortOrder()
    {
        var folderRepo = new SourceFolderRepository(_connectionFactory);
        var folderId = folderRepo.Add(new SourceFolder { Path = @"C:\Videos\Paged", AddedDate = DateTime.UtcNow.ToString("o") });

        var videoRepo = new VideoRepository(_connectionFactory);
        var videos = new List<Video>
        {
            new Video { Path = @"C:\Videos\Paged\a.mp4", Filename = "a.mp4", SizeBytes = 100, DurationSeconds = 10, ResolutionWidth = 640, ResolutionHeight = 480, DateModified = "2026-08-01T00:00:00Z", Status = VideoStatus.Ok, SourceFolderId = folderId },
            new Video { Path = @"C:\Videos\Paged\b.mp4", Filename = "b.mp4", SizeBytes = 300, DurationSeconds = 30, ResolutionWidth = 1920, ResolutionHeight = 1080, DateModified = "2026-08-03T00:00:00Z", Status = VideoStatus.Ok, SourceFolderId = folderId },
            new Video { Path = @"C:\Videos\Paged\c.mp4", Filename = "c.mp4", SizeBytes = 200, DurationSeconds = 20, ResolutionWidth = 1280, ResolutionHeight = 720, DateModified = "2026-08-02T00:00:00Z", Status = VideoStatus.Ok, SourceFolderId = folderId }
        };
        videoRepo.AddRange(videos);

        // Sort by Name Ascending, Page size 2, offset 0
        var (p1Items, count1) = videoRepo.GetPagedSorted(VideoSortField.Name, SortDirection.Ascending, 0, 2);
        Assert.Equal(3, count1);
        var p1List = p1Items.ToList();
        Assert.Equal(2, p1List.Count);
        Assert.Equal("a.mp4", p1List[0].Filename);
        Assert.Equal("b.mp4", p1List[1].Filename);

        // Page 2: offset 2, limit 2
        var (p2Items, count2) = videoRepo.GetPagedSorted(VideoSortField.Name, SortDirection.Ascending, 2, 2);
        Assert.Equal(3, count2);
        var p2List = p2Items.ToList();
        Assert.Single(p2List);
        Assert.Equal("c.mp4", p2List[0].Filename);

        // Sort by Size Descending
        var (sizeDescItems, _) = videoRepo.GetPagedSorted(VideoSortField.Size, SortDirection.Descending, 0, 3);
        var sizeDescList = sizeDescItems.ToList();
        Assert.Equal("b.mp4", sizeDescList[0].Filename); // 300 bytes
        Assert.Equal("c.mp4", sizeDescList[1].Filename); // 200 bytes
        Assert.Equal("a.mp4", sizeDescList[2].Filename); // 100 bytes

        // Sort by Duration Ascending
        var (durAscItems, _) = videoRepo.GetPagedSorted(VideoSortField.Duration, SortDirection.Ascending, 0, 3);
        var durAscList = durAscItems.ToList();
        Assert.Equal("a.mp4", durAscList[0].Filename); // 10s
        Assert.Equal("c.mp4", durAscList[1].Filename); // 20s
        Assert.Equal("b.mp4", durAscList[2].Filename); // 30s
    }

    [Fact]
    // Implements spec §4.2: Browsing - Tests composed VideoQueryFilter (search, duration bucket, resolution, date) in SQL
    public void VideoRepository_GetPagedSorted_WithComposedFilters_ReturnsFilteredAndSortedResults()
    {
        var folderRepo = new SourceFolderRepository(_connectionFactory);
        var folderId1 = folderRepo.Add(new SourceFolder { Path = @"C:\Videos\Filter1", AddedDate = DateTime.UtcNow.ToString("o") });
        var folderId2 = folderRepo.Add(new SourceFolder { Path = @"C:\Videos\Filter2", AddedDate = DateTime.UtcNow.ToString("o") });

        var videoRepo = new VideoRepository(_connectionFactory);
        var videos = new List<Video>
        {
            new Video { Path = @"C:\Videos\Filter1\vacation_beach.mp4", Filename = "vacation_beach.mp4", SizeBytes = 500, DurationSeconds = 120, ResolutionWidth = 1920, ResolutionHeight = 1080, DateModified = DateTime.UtcNow.AddDays(-2).ToString("o"), Status = VideoStatus.Ok, SourceFolderId = folderId1 },
            new Video { Path = @"C:\Videos\Filter1\action_movie.mkv", Filename = "action_movie.mkv", SizeBytes = 1500, DurationSeconds = 3600, ResolutionWidth = 3840, ResolutionHeight = 2160, DateModified = DateTime.UtcNow.AddDays(-10).ToString("o"), Status = VideoStatus.Ok, SourceFolderId = folderId1 },
            new Video { Path = @"C:\Videos\Filter2\vacation_mountain.mp4", Filename = "vacation_mountain.mp4", SizeBytes = 800, DurationSeconds = 250, ResolutionWidth = 1280, ResolutionHeight = 720, DateModified = DateTime.UtcNow.AddDays(-1).ToString("o"), Status = VideoStatus.Ok, SourceFolderId = folderId2 }
        };
        videoRepo.AddRange(videos);

        // 1. Filename search filter ("vacation")
        var searchFilter = new VideoQueryFilter { SearchQuery = "vacation" };
        var (searchItems, searchCount) = videoRepo.GetPagedSorted(searchFilter, VideoSortField.Name, SortDirection.Ascending, 0, 10);
        Assert.Equal(2, searchCount);
        Assert.All(searchItems, item => Assert.Contains("vacation", item.Filename));

        // 2. Duration bucket filter (2 to 5 min = 120-300s)
        var durationFilter = new VideoQueryFilter { DurationBucket = DurationBucketFilter.Min2To5 };
        var (durItems, durCount) = videoRepo.GetPagedSorted(durationFilter, VideoSortField.Name, SortDirection.Ascending, 0, 10);
        Assert.Equal(2, durCount);
        Assert.All(durItems, item => Assert.True(item.DurationSeconds < 300));

        // 3. Resolution filter (4K)
        var resFilter = new VideoQueryFilter { Resolution = ResolutionFilter.Res4K };
        var (resItems, resCount) = videoRepo.GetPagedSorted(resFilter, VideoSortField.Name, SortDirection.Ascending, 0, 10);
        Assert.Single(resItems);
        Assert.Equal("action_movie.mkv", resItems.First().Filename);

        // 4. Per-folder filter (Folder 2)
        var folderFilter = new VideoQueryFilter { SourceFolderId = folderId2 };
        var (folderItems, folderCount) = videoRepo.GetPagedSorted(folderFilter, VideoSortField.Name, SortDirection.Ascending, 0, 10);
        Assert.Single(folderItems);
        Assert.Equal("vacation_mountain.mp4", folderItems.First().Filename);

        // 5. Composed filters: Search "vacation" + FolderId1 + Duration Min2To5 + Sort Size Descending
        var composedFilter = new VideoQueryFilter
        {
            SearchQuery = "vacation",
            SourceFolderId = folderId1,
            DurationBucket = DurationBucketFilter.Min2To5
        };
        var (composedItems, composedCount) = videoRepo.GetPagedSorted(composedFilter, VideoSortField.Size, SortDirection.Descending, 0, 10);
        Assert.Single(composedItems);
        Assert.Equal("vacation_beach.mp4", composedItems.First().Filename);
    }

    [Fact]
    // Implements spec §4.2: Browsing - Tests VideoRepository GetPagedSorted with FolderPathPrefix filter
    public void VideoRepository_GetPagedSorted_WithFolderPathPrefix_ReturnsOnlyVideosInFolderAndSubfolders()
    {
        var folderRepo = new SourceFolderRepository(_connectionFactory);
        var videoRepo = new VideoRepository(_connectionFactory);

        var folderId = folderRepo.Add(new SourceFolder { Path = @"C:\Media", AddedDate = DateTime.UtcNow.ToString("o") });

        videoRepo.Add(new Video
        {
            SourceFolderId = folderId,
            Path = @"C:\Media\Action\movie1.mp4",
            Filename = "movie1.mp4",
            SizeBytes = 100,
            DurationSeconds = 100,
            ResolutionWidth = 1920,
            ResolutionHeight = 1080,
            Codec = "h264",
            DateModified = DateTime.UtcNow.ToString("o")
        });

        videoRepo.Add(new Video
        {
            SourceFolderId = folderId,
            Path = @"C:\Media\Action\SubGenre\movie2.mp4",
            Filename = "movie2.mp4",
            SizeBytes = 200,
            DurationSeconds = 200,
            ResolutionWidth = 1920,
            ResolutionHeight = 1080,
            Codec = "h264",
            DateModified = DateTime.UtcNow.ToString("o")
        });

        videoRepo.Add(new Video
        {
            SourceFolderId = folderId,
            Path = @"C:\Media\Comedy\movie3.mp4",
            Filename = "movie3.mp4",
            SizeBytes = 300,
            DurationSeconds = 300,
            ResolutionWidth = 1280,
            ResolutionHeight = 720,
            Codec = "h264",
            DateModified = DateTime.UtcNow.ToString("o")
        });

        var actionFilter = new VideoQueryFilter { FolderPathPrefix = @"C:\Media\Action" };
        var (actionItems, actionCount) = videoRepo.GetPagedSorted(actionFilter, VideoSortField.Name, SortDirection.Ascending, 0, 10);

        Assert.Equal(2, actionCount);
        Assert.Contains(actionItems, v => v.Filename == "movie1.mp4");
        Assert.Contains(actionItems, v => v.Filename == "movie2.mp4");
        Assert.DoesNotContain(actionItems, v => v.Filename == "movie3.mp4");

        var subGenreFilter = new VideoQueryFilter { FolderPathPrefix = @"C:\Media\Action\SubGenre" };
        var (subItems, subCount) = videoRepo.GetPagedSorted(subGenreFilter, VideoSortField.Name, SortDirection.Ascending, 0, 10);

        Assert.Equal(1, subCount);
        Assert.Equal("movie2.mp4", subItems.First().Filename);
    }

    [Fact]
    // Implements spec §4.9: Library Stats - Verifies aggregate SQL calculations for count, total size, resolution, and codec breakdown
    public void VideoRepository_GetLibraryStats_AggregateQuery()
    {
        var folderRepo = new SourceFolderRepository(_connectionFactory);
        var videoRepo = new VideoRepository(_connectionFactory);

        var folderId = folderRepo.Add(new SourceFolder { Path = @"C:\Videos\StatsTest", AddedDate = DateTime.UtcNow.ToString("o") });

        var v1 = new Video
        {
            Path = @"C:\Videos\StatsTest\v1.mp4",
            Filename = "v1.mp4",
            SizeBytes = 1000,
            DateModified = DateTime.UtcNow.ToString("o"),
            DateCreated = DateTime.UtcNow.ToString("o"),
            DurationSeconds = 60,
            ResolutionWidth = 1920,
            ResolutionHeight = 1080,
            Codec = "h264",
            Status = "ready",
            SourceFolderId = folderId
        };

        var v2 = new Video
        {
            Path = @"C:\Videos\StatsTest\v2.mp4",
            Filename = "v2.mp4",
            SizeBytes = 2000,
            DateModified = DateTime.UtcNow.ToString("o"),
            DateCreated = DateTime.UtcNow.ToString("o"),
            DurationSeconds = 120,
            ResolutionWidth = 1920,
            ResolutionHeight = 1080,
            Codec = "h264",
            Status = "ready",
            SourceFolderId = folderId
        };

        var v3 = new Video
        {
            Path = @"C:\Videos\StatsTest\v3.mkv",
            Filename = "v3.mkv",
            SizeBytes = 4000,
            DateModified = DateTime.UtcNow.ToString("o"),
            DateCreated = DateTime.UtcNow.ToString("o"),
            DurationSeconds = 180,
            ResolutionWidth = 3840,
            ResolutionHeight = 2160,
            Codec = "h265",
            Status = "ready",
            SourceFolderId = folderId
        };

        videoRepo.AddRange(new[] { v1, v2, v3 });

        var stats = videoRepo.GetLibraryStats();

        Assert.Equal(3, stats.TotalVideoCount);
        Assert.Equal(7000, stats.TotalSizeBytes);

        // Resolution breakdown: 1080p (2 count, 3000 bytes), 4K (1 count, 4000 bytes)
        Assert.Equal(2, stats.ResolutionBreakdown.Count);
        var res1080 = stats.ResolutionBreakdown.FirstOrDefault(r => r.Width == 1920 && r.Height == 1080);
        Assert.NotNull(res1080);
        Assert.Equal(2, res1080.VideoCount);
        Assert.Equal(3000, res1080.TotalSizeBytes);

        var res4K = stats.ResolutionBreakdown.FirstOrDefault(r => r.Width == 3840 && r.Height == 2160);
        Assert.NotNull(res4K);
        Assert.Equal(1, res4K.VideoCount);
        Assert.Equal(4000, res4K.TotalSizeBytes);

        // Codec breakdown: h264 (2 count, 3000 bytes), h265 (1 count, 4000 bytes)
        Assert.Equal(2, stats.CodecBreakdown.Count);
        var codecH264 = stats.CodecBreakdown.FirstOrDefault(c => c.Codec == "h264");
        Assert.NotNull(codecH264);
        Assert.Equal(2, codecH264.VideoCount);
        Assert.Equal(3000, codecH264.TotalSizeBytes);

        var codecH265 = stats.CodecBreakdown.FirstOrDefault(c => c.Codec == "h265");
        Assert.NotNull(codecH265);
        Assert.Equal(1, codecH265.VideoCount);
        Assert.Equal(4000, codecH265.TotalSizeBytes);
    }

    [Fact]
    // Implements spec §3: Target Hash Updates - Tests UpdatePartialHash and UpdateFullHash without overwriting other columns
    public void VideoRepository_TargetedHashUpdates_UpdatesOnlyHashColumns()
    {
        var folderRepo = new SourceFolderRepository(_connectionFactory);
        var folderId = folderRepo.Add(new SourceFolder { Path = @"C:\Videos\HashTest", AddedDate = DateTime.UtcNow.ToString("o") });

        var videoRepo = new VideoRepository(_connectionFactory);
        var video = new Video
        {
            Path = @"C:\Videos\HashTest\sample.mp4",
            Filename = "sample.mp4",
            SizeBytes = 2048,
            DateModified = DateTime.UtcNow.ToString("o"),
            DateCreated = DateTime.UtcNow.ToString("o"),
            DurationSeconds = 45.0,
            ResolutionWidth = 1920,
            ResolutionHeight = 1080,
            Codec = "h264",
            Status = VideoStatus.PendingProbe,
            SourceFolderId = folderId
        };
        var id = videoRepo.Add(video);

        // Update partial hash
        videoRepo.UpdatePartialHash(id, "part_abc123");
        var updatedPartial = videoRepo.GetById(id);
        Assert.NotNull(updatedPartial);
        Assert.Equal("part_abc123", updatedPartial.HashPartial);
        Assert.Null(updatedPartial.HashFull);
        Assert.Equal("sample.mp4", updatedPartial.Filename);

        // Update full hash
        videoRepo.UpdateFullHash(id, "full_def456");
        var updatedFull = videoRepo.GetById(id);
        Assert.NotNull(updatedFull);
        Assert.Equal("part_abc123", updatedFull.HashPartial);
        Assert.Equal("full_def456", updatedFull.HashFull);
        Assert.Equal(45.0, updatedFull.DurationSeconds);
    }

    [Fact]
    // Implements spec §3: Cache Repositories - Tests DeleteAll on ThumbnailCacheRepository and ScrubStripRepository
    public void CacheRepositories_DeleteAll_ClearsAllEntries()
    {
        var thumbRepo = new ThumbnailCacheRepository(_connectionFactory);
        var scrubRepo = new ScrubStripRepository(_connectionFactory);

        thumbRepo.Upsert(new ThumbnailCacheEntry { CacheKey = "k1", FilePath = "f1", LastAccessed = "2026-08-01", SizeBytes = 100 });
        thumbRepo.Upsert(new ThumbnailCacheEntry { CacheKey = "k2", FilePath = "f2", LastAccessed = "2026-08-01", SizeBytes = 200 });
        Assert.Equal(2, thumbRepo.GetAll().Count());

        thumbRepo.DeleteAll();
        Assert.Empty(thumbRepo.GetAll());

        scrubRepo.Upsert(new ScrubStripEntry { CacheKey = "s1", FilePath = "f1", FrameCount = 10, LastAccessed = "2026-08-01", SizeBytes = 500 });
        scrubRepo.Upsert(new ScrubStripEntry { CacheKey = "s2", FilePath = "f2", FrameCount = 10, LastAccessed = "2026-08-01", SizeBytes = 600 });
        Assert.Equal(2, scrubRepo.GetAll().Count());

        scrubRepo.DeleteAll();
        Assert.Empty(scrubRepo.GetAll());
    }

    [Fact]
    // Implements spec §4.7: Batch Tagging - Tests AddTagsToVideos and RemoveTagsFromVideos in single transaction
    public void TagRepository_BatchTagging_AddsAndRemovesTagsAcrossMultipleVideos()
    {
        var folderRepo = new SourceFolderRepository(_connectionFactory);
        var folderId = folderRepo.Add(new SourceFolder { Path = @"C:\Videos\BatchTag", AddedDate = DateTime.UtcNow.ToString("o") });

        var videoRepo = new VideoRepository(_connectionFactory);
        var v1 = videoRepo.Add(new Video { Path = @"C:\Videos\BatchTag\v1.mp4", Filename = "v1.mp4", SizeBytes = 100, DateModified = "2026-08-01", DateCreated = "2026-08-01", Status = "ok", SourceFolderId = folderId });
        var v2 = videoRepo.Add(new Video { Path = @"C:\Videos\BatchTag\v2.mp4", Filename = "v2.mp4", SizeBytes = 100, DateModified = "2026-08-01", DateCreated = "2026-08-01", Status = "ok", SourceFolderId = folderId });
        var v3 = videoRepo.Add(new Video { Path = @"C:\Videos\BatchTag\v3.mp4", Filename = "v3.mp4", SizeBytes = 100, DateModified = "2026-08-01", DateCreated = "2026-08-01", Status = "ok", SourceFolderId = folderId });

        var tagRepo = new TagRepository(_connectionFactory);
        var tagId = tagRepo.AddTag(new Tag { Name = "BatchTagTest", Color = "#00FF00" });

        // Add tag to v1, v2, v3 in batch
        tagRepo.AddTagsToVideos(new[] { v1, v2, v3 }, tagId);

        var videoIdsWithTag = tagRepo.GetVideoIdsForTag(tagId).ToList();
        Assert.Equal(3, videoIdsWithTag.Count);
        Assert.Contains(v1, videoIdsWithTag);
        Assert.Contains(v2, videoIdsWithTag);
        Assert.Contains(v3, videoIdsWithTag);

        // Remove tag from v1, v2 in batch
        tagRepo.RemoveTagsFromVideos(new[] { v1, v2 }, tagId);

        var remaining = tagRepo.GetVideoIdsForTag(tagId).ToList();
        Assert.Single(remaining);
        Assert.Equal(v3, remaining[0]);
    }

    [Fact]
    // Implements spec §4.2: Browsing - DeleteByPathPrefix removes exactly the rows beneath a folder.
    // The predicate became an indexed half-open range (migration 007) rather than a LIKE scan, so
    // this pins the semantics that change had to preserve: case-insensitive matching, and no bleed
    // into sibling folders whose names merely start with the same characters.
    public void VideoRepository_DeleteByPathPrefix_RemovesOnlyRowsBeneathFolder()
    {
        var sourceFolderRepo = new SourceFolderRepository(_connectionFactory);
        var videoRepo = new VideoRepository(_connectionFactory);

        long sfId = sourceFolderRepo.Add(new SourceFolder
        {
            Path = @"C:\Videos",
            AddedDate = DateTime.UtcNow.ToString("o")
        });

        void AddVideo(string path) => videoRepo.Add(new Video
        {
            Path = path,
            Filename = Path.GetFileName(path),
            SizeBytes = 1,
            DateModified = DateTime.UtcNow.ToString("o"),
            DateCreated = DateTime.UtcNow.ToString("o"),
            Status = "ok",
            SourceFolderId = sfId
        });

        AddVideo(@"C:\Videos\Trip\a.mp4");
        AddVideo(@"C:\Videos\Trip\Nested\b.mp4");
        AddVideo(@"C:\Videos\TRIP\c.mp4");          // same folder, different recorded casing
        AddVideo(@"C:\Videos\TripAdvisor\d.mp4");   // sibling sharing a name prefix - must survive
        AddVideo(@"C:\Videos\Other\e.mp4");

        int deleted = videoRepo.DeleteByPathPrefix(@"C:\Videos\Trip\");

        Assert.Equal(3, deleted);

        var survivors = videoRepo.GetAll().Select(v => v.Path).ToList();
        Assert.Equal(2, survivors.Count);
        Assert.Contains(@"C:\Videos\TripAdvisor\d.mp4", survivors);
        Assert.Contains(@"C:\Videos\Other\e.mp4", survivors);
    }
}
