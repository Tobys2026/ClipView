using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Microsoft.Data.Sqlite;
using VideoSorter.Core.Models;
using VideoSorter.Core.Services;
using VideoSorter.Data;
using VideoSorter.Data.Repositories;
using Xunit;
using Xunit.Abstractions;

namespace VideoSorter.Tests;

// Implements spec §4.2 & Phase 5 requirement: Profiles scrolling frame timing and virtualized collection performance at 2000 items
public class VirtualizedProfilingTests : IDisposable
{
    private readonly string _dbPath;
    private readonly DatabaseConnectionFactory _connectionFactory;
    private readonly ITestOutputHelper _output;

    public VirtualizedProfilingTests(ITestOutputHelper output)
    {
        _output = output;
        _dbPath = Path.Combine(Path.GetTempPath(), $"videosorter_profile_{Guid.NewGuid()}.db");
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
    // Implements spec §4.2: Browsing - Profiles scanning 2000 synthetic videos and simulates virtualized scrolling viewport access
    public void Profile_2000_Items_Scrolling_And_SQL_Sorting()
    {
        var folderRepo = new SourceFolderRepository(_connectionFactory);
        var folderId = folderRepo.Add(new SourceFolder { Path = @"C:\SyntheticFixtures", AddedDate = DateTime.UtcNow.ToString("o") });

        var videoRepo = new VideoRepository(_connectionFactory);

        // 1. Populate 2,000 synthetic video records in SQLite
        var syntheticVideos = new List<Video>();
        var random = new Random(42);
        for (int i = 0; i < 2000; i++)
        {
            syntheticVideos.Add(new Video
            {
                Path = $@"C:\SyntheticFixtures\Folder_{i % 8:D2}\video_{i:D4}.mp4",
                Filename = $"video_{i:D4}.mp4",
                SizeBytes = (long)(random.NextDouble() * 1024 * 1024 * 1024),
                DurationSeconds = random.Next(10, 7200),
                ResolutionWidth = i % 4 == 0 ? 3840 : (i % 4 == 1 ? 1920 : 1280),
                ResolutionHeight = i % 4 == 0 ? 2160 : (i % 4 == 1 ? 1080 : 720),
                Codec = "h264",
                DateModified = DateTime.UtcNow.AddMinutes(-i).ToString("o"),
                DateCreated = DateTime.UtcNow.AddMinutes(-i - 100).ToString("o"),
                Status = i % 20 == 0 ? VideoStatus.PendingProbe : VideoStatus.Ok,
                SourceFolderId = folderId
            });
        }

        var insertSw = Stopwatch.StartNew();
        videoRepo.AddRange(syntheticVideos);
        insertSw.Stop();
        _output.WriteLine($"DB Insertion of 2,000 items: {insertSw.ElapsedMilliseconds} ms");

        // 2. Benchmark SQL Sorting across all 5 fields
        var sortFields = new[] { VideoSortField.Name, VideoSortField.Date, VideoSortField.Size, VideoSortField.Duration, VideoSortField.Resolution };
        foreach (var field in sortFields)
        {
            var sortSw = Stopwatch.StartNew();
            var (items, count) = videoRepo.GetPagedSorted(field, SortDirection.Descending, 0, 50);
            sortSw.Stop();

            Assert.Equal(2000, count);
            Assert.Equal(50, items.Count());
            _output.WriteLine($"SQL Sort by {field} (DESC) offset 0 limit 50: {sortSw.ElapsedMilliseconds} ms ({sortSw.Elapsed.TotalMicroseconds:F0} µs)");
            Assert.True(sortSw.ElapsedMilliseconds < 200, $"SQL sorting by {field} should take under 200ms (got {sortSw.ElapsedMilliseconds}ms)");
        }

        // 3. Simulate continuous UI viewport scrolling across 2,000 items (viewport size 30 items)
        int viewportSize = 30;
        int totalFramesSimulated = 0;
        var scrollTimesMs = new List<double>();

        for (int scrollOffset = 0; scrollOffset <= 2000 - viewportSize; scrollOffset += 5) // simulate scrolling down 5 items per frame
        {
            var frameSw = Stopwatch.StartNew();
            var (visibleChunk, _) = videoRepo.GetPagedSorted(VideoSortField.Name, SortDirection.Ascending, scrollOffset, viewportSize);
            _ = visibleChunk.ToList(); // realize items in viewport frame
            frameSw.Stop();

            scrollTimesMs.Add(frameSw.Elapsed.TotalMilliseconds);
            totalFramesSimulated++;
        }

        double avgFrameFetchMs = scrollTimesMs.Average();
        double maxFrameFetchMs = scrollTimesMs.Max();
        _output.WriteLine($"Simulated 2,000-item Viewport Scroll: {totalFramesSimulated} frames processed.");
        _output.WriteLine($"Average Viewport Fetch Time: {avgFrameFetchMs:F3} ms per frame ({avgFrameFetchMs * 1000:F0} µs)");
        _output.WriteLine($"Max Viewport Fetch Time: {maxFrameFetchMs:F3} ms");

        // Target: 60 FPS = 16.6ms frame budget. Database frame fetch must take < 5ms to leave > 11ms for UI rendering.
        Assert.True(avgFrameFetchMs < 5.0, $"Average frame fetch time ({avgFrameFetchMs:F2} ms) is under 5.0 ms target for 60fps scrolling.");
    }
}
