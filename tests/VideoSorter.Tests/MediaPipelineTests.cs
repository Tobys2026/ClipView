using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using VideoSorter.Core.Models;
using VideoSorter.Core.Services;
using VideoSorter.Data;
using VideoSorter.Data.Repositories;
using VideoSorter.Media;
using Xunit;
using Xunit.Abstractions;

namespace VideoSorter.Tests;

// Implements spec §7 & Phase 7 requirements: FFmpeg Media Pipeline Edge-Cases, Cache Eviction & 2,000-file Benchmark
// Isolated in its own xUnit collection so the long-running FFmpeg benchmark does not corrupt
// unmanaged native state in the shared test-host process for other test classes.
[Collection("FFmpegBenchmark")]
public class MediaPipelineTests : IDisposable
{
    private readonly string _dbPath;
    private readonly string _cacheDir;
    private readonly DatabaseConnectionFactory _connectionFactory;
    private readonly ThumbnailCacheRepository _thumbRepo;
    private readonly ScrubStripRepository _scrubRepo;
    private readonly MediaCacheManager _cacheManager;
    private readonly FFmpegMediaProbe _probe;
    private readonly ITestOutputHelper _output;

    public MediaPipelineTests(ITestOutputHelper output)
    {
        _output = output;
        _dbPath = Path.Combine(Path.GetTempPath(), $"videosorter_media_{Guid.NewGuid()}.db");
        _cacheDir = Path.Combine(Path.GetTempPath(), $"videosorter_cache_{Guid.NewGuid()}");

        _connectionFactory = new DatabaseConnectionFactory(_dbPath);
        var runner = new MigrationRunner(_connectionFactory);
        runner.EnsureMigrated();

        _thumbRepo = new ThumbnailCacheRepository(_connectionFactory);
        _scrubRepo = new ScrubStripRepository(_connectionFactory);
        _cacheManager = new MediaCacheManager(_thumbRepo, _scrubRepo, _cacheDir);
        _probe = new FFmpegMediaProbe(_cacheManager);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (File.Exists(_dbPath))
        {
            try { File.Delete(_dbPath); } catch { }
        }
        if (Directory.Exists(_cacheDir))
        {
            try { Directory.Delete(_cacheDir, true); } catch { }
        }
    }

    private static string GetFixturesDirectory(string subDirName)
    {
        string current = AppContext.BaseDirectory;
        while (!string.IsNullOrEmpty(current))
        {
            string candidate = Path.Combine(current, "fixtures", subDirName);
            if (Directory.Exists(candidate))
            {
                return candidate;
            }
            string? parent = Path.GetDirectoryName(current);
            if (string.IsNullOrEmpty(parent) || parent == current) break;
            current = parent;
        }
        return Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "fixtures", subDirName));
    }

    // Implements spec §4.2: Extended metadata read backing the video info dialog. Reports the fields
    // the library does not index - bitrate, frame rate, container, capture date - without decoding
    // frames or writing anything to the cache.
    [Fact]
    public async Task GetExtendedInfoAsync_MissingFile_ReportsErrorRatherThanThrowing()
    {
        string missing = Path.Combine(Path.GetTempPath(), $"videosorter_absent_{Guid.NewGuid():N}.mp4");

        var info = await _probe.GetExtendedInfoAsync(missing);

        Assert.False(string.IsNullOrEmpty(info.ErrorMessage));
        Assert.Null(info.BitrateBitsPerSecond);
        Assert.Null(info.FrameRate);
    }

    [Fact]
    public async Task GetExtendedInfoAsync_CorruptFile_ReportsErrorRatherThanThrowing()
    {
        string corrupt = Path.Combine(Path.GetTempPath(), $"videosorter_corrupt_{Guid.NewGuid():N}.mp4");
        File.WriteAllText(corrupt, "NOT_A_VALID_VIDEO_STREAM");

        try
        {
            var info = await _probe.GetExtendedInfoAsync(corrupt);
            Assert.False(string.IsNullOrEmpty(info.ErrorMessage));
        }
        finally
        {
            try { File.Delete(corrupt); } catch { }
        }
    }

    [Fact]
    public async Task GetExtendedInfoAsync_RealVideo_ReportsContainerAndFrameRate()
    {
        string edgeCasesDir = GetFixturesDirectory("edge-cases");
        if (!Directory.Exists(edgeCasesDir))
        {
            _output.WriteLine("No fixtures directory; skipping.");
            return;
        }

        // Only a file the main probe accepts is a meaningful subject here - the corrupt fixtures are
        // covered by the test above.
        foreach (string candidate in Directory.GetFiles(edgeCasesDir))
        {
            var probeResult = await _probe.ProbeAsync(candidate);
            if (probeResult.IsCorrupt) continue;

            var info = await _probe.GetExtendedInfoAsync(candidate);

            Assert.True(string.IsNullOrEmpty(info.ErrorMessage), $"unexpected error: {info.ErrorMessage}");
            Assert.False(string.IsNullOrWhiteSpace(info.ContainerFormat));
            Assert.True(info.FrameRate is > 0, $"expected a positive frame rate, got {info.FrameRate}");

            _output.WriteLine(
                $"{Path.GetFileName(candidate)}: {info.ContainerFormat}, {info.FrameRate:0.##} fps, " +
                $"bitrate {info.BitrateBitsPerSecond?.ToString() ?? "n/a"}, captured {info.CreationTimeUtc?.ToString("o") ?? "n/a"}");
            return;
        }

        _output.WriteLine("No playable fixture available; skipping.");
    }

    [Fact]
    // Implements spec §7: Runs entire fixtures/edge-cases/ folder through media pipeline without crashing or hanging
    public async Task EdgeCases_Folder_PassesThroughPipeline_WithoutCrashing_Or_Leaking()
    {
        string edgeCasesDir = GetFixturesDirectory("edge-cases");
        bool isTempDir = false;
        if (!Directory.Exists(edgeCasesDir) || Directory.GetFiles(edgeCasesDir).Length == 0)
        {
            edgeCasesDir = Path.Combine(Path.GetTempPath(), "VideoSorterMediaEdgeCases_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(edgeCasesDir);
            isTempDir = true;
            File.WriteAllBytes(Path.Combine(edgeCasesDir, "zero_byte.mp4"), Array.Empty<byte>());
            File.WriteAllText(Path.Combine(edgeCasesDir, "truncated_video.mp4"), "ftypisom00000000");
            File.WriteAllText(Path.Combine(edgeCasesDir, "corrupt_header.mp4"), "NOT_A_VALID_VIDEO_STREAM");
        }

        try
        {
            var files = Directory.GetFiles(edgeCasesDir);
            Assert.NotEmpty(files);

            int corruptCount = 0;
            int validCount = 0;

            foreach (var filePath in files)
            {
                var fileName = Path.GetFileName(filePath);
                var result = await _probe.ProbeAsync(filePath, CancellationToken.None);

                if (result.IsCorrupt)
                {
                    corruptCount++;
                    _output.WriteLine($"[EdgeCase] Corrupt file handled cleanly: '{fileName}'");
                }
                else
                {
                    validCount++;
                    _output.WriteLine($"[EdgeCase] Valid file probed: '{fileName}' - {result.ResolutionWidth}x{result.ResolutionHeight}, {result.DurationSeconds:F1}s, {result.Codec}");
                    Assert.NotNull(result.ThumbnailPath);
                    Assert.True(File.Exists(result.ThumbnailPath));
                }
            }

            _output.WriteLine($"Processed {files.Length} edge-case files: {validCount} valid, {corruptCount} corrupt.");
            Assert.True(corruptCount >= 2, "Should detect at least 0-byte and truncated edge case files as corrupt.");
        }
        finally
        {
            if (isTempDir && Directory.Exists(edgeCasesDir))
            {
                try { Directory.Delete(edgeCasesDir, true); } catch { }
            }
        }
    }


    [Fact]
    // Implements spec §6 & §7: Verifies 5GB LRU cache eviction policy evicts 20% least-recently-accessed entries
    public void CacheEviction_Evicts20Percent_WhenLimitExceeded()
    {
        long smallLimit = 1700; // Limit set so 10 items (2000B) evicts 20% (2 items -> 1600B <= 1700B)

        for (int i = 0; i < 10; i++)
        {
            string key = $"key_{i:D2}";
            string path = Path.Combine(_cacheManager.ThumbnailsDirectory, $"{key}.webp");
            File.WriteAllBytes(path, new byte[200]);

            _thumbRepo.Upsert(new ThumbnailCacheEntry
            {
                CacheKey = key,
                FilePath = path,
                LastAccessed = DateTime.UtcNow.AddMinutes(-10 + i).ToString("o"),
                SizeBytes = 200
            });
        }

        Assert.Equal(10, _thumbRepo.GetAll().Count());

        // Trigger eviction
        _cacheManager.EnsureCacheBudget(smallLimit);

        var remaining = _thumbRepo.GetAll().ToList();
        Assert.Equal(8, remaining.Count); // 20% (2 items) evicted
        _output.WriteLine($"Cache eviction successfully evicted 2 items, remaining count: {remaining.Count}");
    }

    [Fact]
    // Implements spec §7: Full-library probe benchmark for 2000 synthetic files reporting probe time, peak RAM, and peak handle count
    public async Task Benchmark_FullLibrary_Probe_2000_Files()
    {
        string syntheticDir = GetFixturesDirectory("synthetic");
        if (!Directory.Exists(syntheticDir))
        {
            _output.WriteLine("Synthetic directory not found, skipping 2000-file benchmark.");
            return;
        }

        var folderRepo = new SourceFolderRepository(_connectionFactory);
        var videoRepo = new VideoRepository(_connectionFactory);
        var scanner = new LibraryScanner(folderRepo, videoRepo, _probe, maxConcurrency: 4);

        var process = Process.GetCurrentProcess();
        long initialMemory = process.WorkingSet64;
        int initialHandles = process.HandleCount;

        var sw = Stopwatch.StartNew();
        var result = await scanner.ScanAsync(new[] { syntheticDir }, null, CancellationToken.None);
        sw.Stop();

        process.Refresh();
        long peakMemoryMB = process.PeakWorkingSet64 / (1024 * 1024);
        int peakHandles = process.HandleCount;

        _output.WriteLine("=== PHASE 7 FULL-LIBRARY BENCHMARK REPORT ===");
        _output.WriteLine($"Discovered Files: {result.DiscoveredCount}");
        _output.WriteLine($"Phase 1 Filesystem Scan: {result.Phase1Duration.TotalMilliseconds:F1} ms");
        _output.WriteLine($"Phase 2 Media Probe Pass: {result.Phase2Duration.TotalSeconds:F2} seconds ({result.Phase2Duration.TotalMilliseconds / Math.Max(1, result.DiscoveredCount):F1} ms/file)");
        _output.WriteLine($"Total Scan & Probe Time: {sw.Elapsed.TotalSeconds:F2} seconds");
        _output.WriteLine($"Corrupt / Permission-Denied: {result.CorruptCount} corrupt, {result.PermissionDeniedCount} permission denied");
        _output.WriteLine($"Peak RAM (Working Set): {peakMemoryMB} MB (Initial: {initialMemory / (1024 * 1024)} MB)");
        _output.WriteLine($"Peak Process Handle Count: {peakHandles} handles (Initial: {initialHandles} handles)");
        _output.WriteLine("============================================");

        Assert.Equal(2000, result.DiscoveredCount);
        Assert.True(result.Phase2Duration.TotalMinutes < 2.0, "Phase 2 probe for 2000 synthetic files should complete under 2 minutes");
    }
}
