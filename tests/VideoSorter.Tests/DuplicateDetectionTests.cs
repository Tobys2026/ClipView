using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using VideoSorter.Core.Models;
using VideoSorter.Core.Repositories;
using VideoSorter.Core.Services;
using VideoSorter.Data;
using VideoSorter.Data.Repositories;
using Xunit;
using Xunit.Abstractions;

namespace VideoSorter.Tests;

// Implements spec §4.8: Duplicate Detection - Unit & Integration Validation Tests
public class DuplicateDetectionTests : IDisposable
{
    private readonly ITestOutputHelper _output;
    private readonly string _tempDbPath;
    private readonly string _tempTestDir;
    private readonly DatabaseConnectionFactory _connectionFactory;
    private readonly SourceFolderRepository _sourceFolderRepo;
    private readonly VideoRepository _videoRepo;
    private readonly long _sourceFolderId;

    public DuplicateDetectionTests(ITestOutputHelper output)
    {
        _output = output;
        _tempTestDir = Path.Combine(Path.GetTempPath(), "VideoSorter_DupTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempTestDir);

        _tempDbPath = Path.Combine(_tempTestDir, "test_library.db");
        _connectionFactory = new DatabaseConnectionFactory(_tempDbPath);

        var migrationRunner = new MigrationRunner(_connectionFactory);
        migrationRunner.EnsureMigrated();

        _sourceFolderRepo = new SourceFolderRepository(_connectionFactory);
        _videoRepo = new VideoRepository(_connectionFactory);

        _sourceFolderId = _sourceFolderRepo.Add(new SourceFolder { Path = _tempTestDir });
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempTestDir))
            {
                Directory.Delete(_tempTestDir, true);
            }
        }
        catch
        {
            // Ignore cleanup exceptions
        }
    }

    [Fact]
    public async Task StagedDuplicateDetector_Unit_RejectsSameSizeDifferentContent_AtStage2()
    {
        // Arrange: Create 3 files of 10MB each
        // File 1 & 2: Byte-identical
        // File 3: Same size, identical first 4MB, but mutated byte in last 4MB
        int fileSize = 10 * 1024 * 1024; // 10MB
        byte[] baseBytes = new byte[fileSize];
        new Random(42).NextBytes(baseBytes);

        string file1 = Path.Combine(_tempTestDir, "file1.mp4");
        string file2 = Path.Combine(_tempTestDir, "file2.mp4");
        string file3 = Path.Combine(_tempTestDir, "file3_mutated_end.mp4");

        File.WriteAllBytes(file1, baseBytes);
        File.WriteAllBytes(file2, baseBytes);

        byte[] mutatedBytes = (byte[])baseBytes.Clone();
        mutatedBytes[fileSize - 100] ^= 0xFF; // Mutate byte near end (within last 4MB)
        File.WriteAllBytes(file3, mutatedBytes);

        _videoRepo.Add(new Video { Path = file1, Filename = "file1.mp4", SizeBytes = fileSize, Status = VideoStatus.Ok, SourceFolderId = _sourceFolderId });
        _videoRepo.Add(new Video { Path = file2, Filename = "file2.mp4", SizeBytes = fileSize, Status = VideoStatus.Ok, SourceFolderId = _sourceFolderId });
        _videoRepo.Add(new Video { Path = file3, Filename = "file3_mutated_end.mp4", SizeBytes = fileSize, Status = VideoStatus.Ok, SourceFolderId = _sourceFolderId });

        var detector = new StagedDuplicateDetector();

        // Act
        var result = await detector.ScanForDuplicatesAsync(_videoRepo);

        // Assert
        _output.WriteLine($"Stage 1 candidates (Size): {result.Stage1SizeCandidates}");
        _output.WriteLine($"Stage 2 candidates (Partial Hash): {result.Stage2PartialHashCandidates}");
        _output.WriteLine($"Stage 3 candidates (Full Hash): {result.Stage3FullHashCandidates}");

        Assert.Equal(3, result.Stage1SizeCandidates); // All 3 files match size
        Assert.Equal(2, result.Stage2PartialHashCandidates); // File 3 rejected at Stage 2!
        Assert.Equal(2, result.Stage3FullHashCandidates); // Only File 1 and File 2 reach Stage 3

        Assert.Single(result.DuplicateGroups);
        var group = result.DuplicateGroups[0];
        Assert.Equal(2, group.Videos.Count);
        Assert.Contains(group.Videos, v => v.Filename == "file1.mp4");
        Assert.Contains(group.Videos, v => v.Filename == "file2.mp4");

        // Verify hash_partial and hash_full were saved to DB
        var dbFile1 = _videoRepo.GetByPath(file1);
        Assert.NotNull(dbFile1?.HashPartial);
        Assert.NotNull(dbFile1?.HashFull);

        var dbFile3 = _videoRepo.GetByPath(file3);
        Assert.NotNull(dbFile3?.HashPartial);
        Assert.Null(dbFile3?.HashFull); // File 3 was rejected at Stage 2 and never full-hashed!
    }

    [Fact]
    public async Task StagedDuplicateDetector_Integration_ValidatesAgainstSyntheticFixtureLibrary()
    {
        string syntheticDir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "fixtures", "synthetic"));
        if (!Directory.Exists(syntheticDir))
        {
            _output.WriteLine($"Synthetic directory '{syntheticDir}' not found. Skipping integration test.");
            return;
        }

        var files = Directory.GetFiles(syntheticDir, "*.*", SearchOption.AllDirectories);
        if (files.Length < 100)
        {
            _output.WriteLine($"Synthetic directory has only {files.Length} files. Skipping integration test.");
            return;
        }

        _output.WriteLine($"Indexing {files.Length} synthetic fixture files into database...");
        foreach (var file in files)
        {
            var fi = new FileInfo(file);
            _videoRepo.Add(new Video
            {
                Path = file,
                Filename = fi.Name,
                SizeBytes = fi.Length,
                Status = VideoStatus.Ok,
                SourceFolderId = _sourceFolderId
            });
        }

        var detector = new StagedDuplicateDetector();
        var progressLog = new System.Text.StringBuilder();
        var progress = new Progress<DuplicateScanProgress>(p =>
        {
            progressLog.AppendLine($"[Stage {p.CurrentStage}] {p.StatusText}");
        });

        var result = await detector.ScanForDuplicatesAsync(_videoRepo, progress);

        _output.WriteLine($"=== STAGED DUPLICATE DETECTION METRICS ===");
        _output.WriteLine($"Total Files Scanned: {result.TotalFilesScanned}");
        _output.WriteLine($"Stage 1 (Size Match Candidates): {result.Stage1SizeCandidates}");
        _output.WriteLine($"Stage 2 (Partial Hash Candidates): {result.Stage2PartialHashCandidates}");
        _output.WriteLine($"Stage 3 (Full Hash Candidates): {result.Stage3FullHashCandidates}");
        _output.WriteLine($"Duplicate Groups Found: {result.DuplicateGroups.Count}");
        _output.WriteLine($"Total Duplicate Files: {result.TotalDuplicateFilesCount}");
        _output.WriteLine($"Total Reclaimable Bytes: {result.TotalReclaimableBytes:N0} bytes");

        // Verification per Phase 17 prompt & spec §4.8:
        // 1. Deliberate 100 exact duplicates must be found
        Assert.True(result.DuplicateGroups.Count > 0, "Duplicate groups should be detected.");
        Assert.True(result.TotalDuplicateFilesCount >= 100, $"Expected >= 100 duplicate files, got {result.TotalDuplicateFilesCount}");

        // 2. Validate stage 3 metrics and report count
        Assert.True(result.Stage3FullHashCandidates > 0, "Candidates must reach Stage 3.");
        _output.WriteLine($"[REPORT] {result.Stage3FullHashCandidates} files reached Stage 3 full hashing out of {result.TotalFilesScanned} total files scanned.");
    }

    private class ShortReadStream : Stream
    {
        private readonly byte[] _data;
        private readonly int _maxReadChunk;
        private long _position;

        public ShortReadStream(byte[] data, int maxReadChunk = 1024)
        {
            _data = data;
            _maxReadChunk = maxReadChunk;
        }

        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => _data.Length;
        public override long Position { get => _position; set => _position = value; }

        public override void Flush() { }

        public override int Read(byte[] buffer, int offset, int count)
        {
            int toRead = Math.Min(count, _maxReadChunk);
            toRead = Math.Min(toRead, (int)(_data.Length - _position));
            if (toRead <= 0) return 0;
            Array.Copy(_data, _position, buffer, offset, toRead);
            _position += toRead;
            return toRead;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            int toRead = Math.Min(buffer.Length, _maxReadChunk);
            toRead = Math.Min(toRead, (int)(_data.Length - _position));
            if (toRead <= 0) return ValueTask.FromResult(0);
            _data.AsMemory((int)_position, toRead).CopyTo(buffer);
            _position += toRead;
            return ValueTask.FromResult(toRead);
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            switch (origin)
            {
                case SeekOrigin.Begin: _position = offset; break;
                case SeekOrigin.Current: _position += offset; break;
                case SeekOrigin.End: _position = _data.Length + offset; break;
            }
            return _position;
        }

        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    [Fact]
    // Implements spec §4.8: Duplicate Detection - One unreadable file must not abandon the scan. An
    // exception escaping the per-file body cancelled the whole Parallel.ForEachAsync, discarding
    // every hash computed so far - on a large library, hours of work lost to one locked file.
    public async Task ScanForDuplicates_OneFileLockedDuringScan_StillReportsRemainingDuplicates()
    {
        byte[] sharedContent = new byte[64 * 1024];
        new Random(4242).NextBytes(sharedContent);

        // Two genuine duplicates, plus a third same-sized file that will be locked before hashing.
        string dupA = Path.Combine(_tempTestDir, "dup_a.mp4");
        string dupB = Path.Combine(_tempTestDir, "dup_b.mp4");
        string locked = Path.Combine(_tempTestDir, "locked.mp4");

        File.WriteAllBytes(dupA, sharedContent);
        File.WriteAllBytes(dupB, sharedContent);
        File.WriteAllBytes(locked, sharedContent);

        foreach (var path in new[] { dupA, dupB, locked })
        {
            _videoRepo.Add(new Video
            {
                Path = path,
                Filename = Path.GetFileName(path),
                SizeBytes = sharedContent.Length,
                DateModified = DateTime.UtcNow.ToString("o"),
                DateCreated = DateTime.UtcNow.ToString("o"),
                Status = "ok",
                SourceFolderId = _sourceFolderId
            });
        }

        var detector = new StagedDuplicateDetector();

        // Hold the third file open with no sharing, so hashing it throws IOException.
        using (var block = new FileStream(locked, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var result = await detector.ScanForDuplicatesAsync(_videoRepo);

            // The scan completed rather than throwing, and the two readable duplicates were found.
            Assert.Single(result.DuplicateGroups);
            var group = result.DuplicateGroups[0];
            Assert.Equal(2, group.Videos.Count);
            Assert.DoesNotContain(group.Videos, v => string.Equals(v.Path, locked, StringComparison.OrdinalIgnoreCase));
        }
    }

    [Fact]
    public async Task ComputePartialHashAsync_ShortReadStream_FillsBufferCompletelyViaReadExactlyAsync()
    {
        int size = 10 * 1024 * 1024;
        byte[] data = new byte[size];
        new Random(12345).NextBytes(data);

        using var memStream = new MemoryStream(data);
        string expectedHash = await StagedDuplicateDetector.ComputePartialHashAsync(memStream);

        using var shortStream = new ShortReadStream(data, maxReadChunk: 4096);
        string actualHash = await StagedDuplicateDetector.ComputePartialHashAsync(shortStream);

        Assert.Equal(expectedHash, actualHash);
    }
}
