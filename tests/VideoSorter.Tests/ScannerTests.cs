using System.Data;
using Microsoft.Data.Sqlite;
using VideoSorter.Core.Models;
using VideoSorter.Core.Repositories;
using VideoSorter.Core.Services;
using VideoSorter.Data;
using VideoSorter.Data.Repositories;
using Xunit.Abstractions;

namespace VideoSorter.Tests;

// Implements spec §4.1: Scanning & Indexing - Two-Phase Scanner Unit Tests & Benchmark
public class ScannerTests : IDisposable
{
    private readonly ITestOutputHelper _output;
    private readonly string _dbPath;
    private readonly DatabaseConnectionFactory _connectionFactory;
    private readonly SourceFolderRepository _sourceFolderRepo;
    private readonly VideoRepository _videoRepo;

    public ScannerTests(ITestOutputHelper output)
    {
        _output = output;
        _dbPath = Path.Combine(Path.GetTempPath(), $"videosorter_test_scanner_{Guid.NewGuid()}.db");
        _connectionFactory = new DatabaseConnectionFactory(_dbPath);
        
        var runner = new MigrationRunner(_connectionFactory);
        runner.EnsureMigrated();

        _sourceFolderRepo = new SourceFolderRepository(_connectionFactory);
        _videoRepo = new VideoRepository(_connectionFactory);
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
    // Implements spec §5: Explicit Non-Goals - Tests rejection of UNC network paths
    public async Task Scan_Rejects_UNC_Network_Paths()
    {
        var scanner = new LibraryScanner(_sourceFolderRepo, _videoRepo, new StubMediaProbe());
        
        var uncPaths = new[] { @"\\server\share\videos", @"\\192.168.1.100\media" };

        foreach (var uncPath in uncPaths)
        {
            var ex = await Assert.ThrowsAsync<ArgumentException>(() => scanner.ScanAsync(new[] { uncPath }));
            Assert.Contains("Network and UNC paths are not supported", ex.Message);
        }
    }

    [Fact]
    // Implements spec §4.1: Scanning & Indexing - Tests scanner full workflow (Phase 1 & Phase 2)
    public async Task Scan_Phase1_And_Phase2_FullWorkflow()
    {
        var tempFolder = Path.Combine(Path.GetTempPath(), $"scanner_workflow_test_{Guid.NewGuid()}");
        Directory.CreateDirectory(tempFolder);

        try
        {
            var validFile = Path.Combine(tempFolder, "sample_valid.mp4");
            File.WriteAllBytes(validFile, new byte[1024]);

            var corruptFile = Path.Combine(tempFolder, "sample_corrupt.mkv");
            File.WriteAllBytes(corruptFile, Array.Empty<byte>()); // 0-byte file marked corrupt by stub

            var stubProbe = new StubMediaProbe(path =>
            {
                if (path.Contains("corrupt"))
                {
                    return new MediaProbeResult(null, null, null, null, IsCorrupt: true, ErrorMessage: "Corrupt clip");
                }
                return new MediaProbeResult(60.0, 1920, 1080, "h264", IsCorrupt: false, ErrorMessage: null);
            });

            var scanner = new LibraryScanner(_sourceFolderRepo, _videoRepo, stubProbe);

            var reports = new List<ScanProgressReport>();
            var progress = new Progress<ScanProgressReport>(r => reports.Add(r));

            var result = await scanner.ScanAsync(new[] { tempFolder }, progress);

            Assert.Equal(2, result.DiscoveredCount);
            Assert.Equal(1, result.CorruptCount);

            var dbVideos = _videoRepo.GetAll().ToList();
            Assert.Equal(2, dbVideos.Count);

            var okVideo = dbVideos.First(v => v.Filename == "sample_valid.mp4");
            Assert.Equal(VideoStatus.Ok, okVideo.Status);
            Assert.Equal(60.0, okVideo.DurationSeconds);
            Assert.Equal(1920, okVideo.ResolutionWidth);

            var corruptVideo = dbVideos.First(v => v.Filename == "sample_corrupt.mkv");
            Assert.Equal(VideoStatus.Corrupt, corruptVideo.Status);
        }
        finally
        {
            if (Directory.Exists(tempFolder))
            {
                try { Directory.Delete(tempFolder, true); } catch { }
            }
        }
    }

    [Fact]
    // Implements spec §4.1: Scanning & Indexing - Benchmarks Phase 1 performance against synthetic fixtures
    public async Task Benchmark_Phase1_Against_Synthetic_Fixtures()
    {
        var repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        var syntheticFixturesPath = Path.Combine(repoRoot, "fixtures", "synthetic");

        if (!Directory.Exists(syntheticFixturesPath))
        {
            // Skip benchmark if fixtures/synthetic/ hasn't been generated yet
            _output.WriteLine($"Skipping synthetic benchmark: directory '{syntheticFixturesPath}' does not exist.");
            return;
        }

        var fileCount = Directory.EnumerateFiles(syntheticFixturesPath, "*.*", SearchOption.AllDirectories).Count();
        _output.WriteLine($"Found {fileCount} synthetic fixture files at '{syntheticFixturesPath}'.");

        var scanner = new LibraryScanner(_sourceFolderRepo, _videoRepo, new StubMediaProbe());
        var result = await scanner.ScanAsync(new[] { syntheticFixturesPath });

        _output.WriteLine($"=== Phase 1 Benchmark Results ===");
        _output.WriteLine($"Discovered Videos: {result.DiscoveredCount}");
        _output.WriteLine($"Phase 1 Duration:  {result.Phase1Duration.TotalMilliseconds:F2} ms ({result.Phase1Duration.TotalSeconds:F3} s)");
        _output.WriteLine($"Phase 2 Duration:  {result.Phase2Duration.TotalMilliseconds:F2} ms ({result.Phase2Duration.TotalSeconds:F3} s)");
        _output.WriteLine($"Permission Denied: {result.PermissionDeniedCount}");

        Assert.True(result.DiscoveredCount > 0, "Phase 1 should discover synthetic fixture video files");
        Assert.True(result.Phase1Duration.TotalSeconds < 5.0, $"Phase 1 took {result.Phase1Duration.TotalSeconds:F2}s, expected < 5.0 seconds for ~2,000 files");
    }
}
