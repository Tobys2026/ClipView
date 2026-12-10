using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using VideoSorter.Core.Services;
using Xunit;

namespace VideoSorter.Tests;

// Implements spec §4.4: Filename Conflict Resolution Unit Tests
public class ConflictResolverTests : IDisposable
{
    private readonly string _testDir;
    private readonly string _sourceDir;
    private readonly string _targetDir;

    public ConflictResolverTests()
    {
        _testDir = Path.Combine(Path.GetTempPath(), $"videosorter_conflict_test_{Guid.NewGuid()}");
        _sourceDir = Path.Combine(_testDir, "Source");
        _targetDir = Path.Combine(_testDir, "Target");

        Directory.CreateDirectory(_sourceDir);
        Directory.CreateDirectory(_targetDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_testDir))
        {
            try { Directory.Delete(_testDir, recursive: true); } catch { }
        }
    }

    [Fact]
    // Implements spec §4.4: Conflict Resolver - Unique auto-rename path generation
    public void GenerateUniqueFilePath_GeneratesSequentialNames()
    {
        string filename = "video.mp4";
        File.WriteAllText(Path.Combine(_targetDir, "video.mp4"), "existing");

        string unique1 = ConflictResolver.GenerateUniqueFilePath(_targetDir, filename);
        Assert.Equal(Path.Combine(_targetDir, "video (1).mp4"), unique1);

        File.WriteAllText(unique1, "existing 1");
        string unique2 = ConflictResolver.GenerateUniqueFilePath(_targetDir, filename);
        Assert.Equal(Path.Combine(_targetDir, "video (2).mp4"), unique2);
    }

    [Fact]
    // Implements spec §4.4: Conflict Resolver - Skip decision omits item from batch
    public async Task ResolveConflicts_SkipDecision_OmitsFile()
    {
        string srcFile = Path.Combine(_sourceDir, "video1.mp4");
        File.WriteAllText(srcFile, "content");
        File.WriteAllText(Path.Combine(_targetDir, "video1.mp4"), "conflict");

        var items = new List<(string SourcePath, long? VideoId)> { (srcFile, 1L) };

        var resolved = await ConflictResolver.ResolveConflictsAsync(
            items,
            _targetDir,
            promptUserCallback: _ => Task.FromResult(new ConflictResolution(ConflictDecision.Skip, false)));

        Assert.Empty(resolved);
    }

    [Fact]
    // Implements spec §4.4: Conflict Resolver - Overwrite decision keeps target path
    public async Task ResolveConflicts_OverwriteDecision_KeepsTargetPath()
    {
        string srcFile = Path.Combine(_sourceDir, "video1.mp4");
        File.WriteAllText(srcFile, "content");
        File.WriteAllText(Path.Combine(_targetDir, "video1.mp4"), "conflict");

        var items = new List<(string SourcePath, long? VideoId)> { (srcFile, 1L) };

        var resolved = await ConflictResolver.ResolveConflictsAsync(
            items,
            _targetDir,
            promptUserCallback: _ => Task.FromResult(new ConflictResolution(ConflictDecision.Overwrite, false)));

        Assert.Single(resolved);
        Assert.Equal(Path.Combine(_targetDir, "video1.mp4"), resolved[0].DestPath);
    }

    [Fact]
    // Implements spec §4.4: Conflict Resolver - Rename decision generates unique target path
    public async Task ResolveConflicts_RenameDecision_GeneratesUniquePath()
    {
        string srcFile = Path.Combine(_sourceDir, "video1.mp4");
        File.WriteAllText(srcFile, "content");
        File.WriteAllText(Path.Combine(_targetDir, "video1.mp4"), "conflict");

        var items = new List<(string SourcePath, long? VideoId)> { (srcFile, 1L) };

        var resolved = await ConflictResolver.ResolveConflictsAsync(
            items,
            _targetDir,
            promptUserCallback: _ => Task.FromResult(new ConflictResolution(ConflictDecision.Rename, false)));

        Assert.Single(resolved);
        Assert.Equal(Path.Combine(_targetDir, "video1 (1).mp4"), resolved[0].DestPath);
    }

    [Fact]
    // Implements spec §4.4: Conflict Resolver - Apply to all option resolves 50 file batch without repeating prompt
    public async Task ResolveConflicts_ApplyToAll_ResolvesEntireBatch()
    {
        var items = new List<(string SourcePath, long? VideoId)>();
        for (int i = 1; i <= 50; i++)
        {
            string fileName = $"clash_{i}.mp4";
            string srcPath = Path.Combine(_sourceDir, fileName);
            string destPath = Path.Combine(_targetDir, fileName);

            File.WriteAllText(srcPath, $"source {i}");
            File.WriteAllText(destPath, $"dest {i}");

            items.Add((srcPath, (long)i));
        }

        int promptCount = 0;
        var resolved = await ConflictResolver.ResolveConflictsAsync(
            items,
            _targetDir,
            promptUserCallback: fileName =>
            {
                promptCount++;
                return Task.FromResult(new ConflictResolution(ConflictDecision.Rename, ApplyToAll: true));
            });

        // Prompt callback should only be invoked ONCE due to ApplyToAll
        Assert.Equal(1, promptCount);
        Assert.Equal(50, resolved.Count);

        for (int i = 0; i < 50; i++)
        {
            string expectedPath = Path.Combine(_targetDir, $"clash_{i + 1} (1).mp4");
            Assert.Equal(expectedPath, resolved[i].DestPath);
        }
    }

    [Fact]
    // Implements regression test: Multiple files with the same filename in a single batch receive distinct auto-renamed paths
    public async Task ResolveConflicts_MultipleFilesWithSameNameInBatch_GeneratesDistinctDestinationPaths()
    {
        string subDir1 = Path.Combine(_sourceDir, "Folder1");
        string subDir2 = Path.Combine(_sourceDir, "Folder2");
        string subDir3 = Path.Combine(_sourceDir, "Folder3");
        Directory.CreateDirectory(subDir1);
        Directory.CreateDirectory(subDir2);
        Directory.CreateDirectory(subDir3);

        string src1 = Path.Combine(subDir1, "sample.mp4");
        string src2 = Path.Combine(subDir2, "sample.mp4");
        string src3 = Path.Combine(subDir3, "sample.mp4");

        File.WriteAllText(src1, "content1");
        File.WriteAllText(src2, "content2");
        File.WriteAllText(src3, "content3");

        // Target folder already has sample.mp4
        File.WriteAllText(Path.Combine(_targetDir, "sample.mp4"), "target_original");

        var items = new List<(string SourcePath, long? VideoId)>
        {
            (src1, 101L),
            (src2, 102L),
            (src3, 103L)
        };

        var resolved = await ConflictResolver.ResolveConflictsAsync(
            items,
            _targetDir,
            promptUserCallback: _ => Task.FromResult(new ConflictResolution(ConflictDecision.Rename, ApplyToAll: true)));

        Assert.Equal(3, resolved.Count);

        var distinctDestinations = new HashSet<string>(resolved.Select(r => r.DestPath), StringComparer.OrdinalIgnoreCase);
        Assert.Equal(3, distinctDestinations.Count);

        Assert.Equal(Path.Combine(_targetDir, "sample (1).mp4"), resolved[0].DestPath);
        Assert.Equal(Path.Combine(_targetDir, "sample (2).mp4"), resolved[1].DestPath);
        Assert.Equal(Path.Combine(_targetDir, "sample (3).mp4"), resolved[2].DestPath);
    }
}
