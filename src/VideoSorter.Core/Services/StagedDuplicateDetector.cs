using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using VideoSorter.Core.Models;
using VideoSorter.Core.Repositories;

namespace VideoSorter.Core.Services;

// Implements spec §4.8: Duplicate Detection - Staged hashing (Size -> Partial Hash -> Full Hash)
public class StagedDuplicateDetector
{
    private const int FourMB = 4 * 1024 * 1024; // 4,194,304 bytes per spec §4.8
    private const int EightMB = 8 * 1024 * 1024; // 8,388,608 bytes

    // Implements spec §4.8: Duplicate Detection - Executes 3-stage duplicate detection pass
    public async Task<DuplicateScanResult> ScanForDuplicatesAsync(
        IVideoRepository videoRepository,
        IProgress<DuplicateScanProgress>? progress = null,
        CancellationToken cancellationToken = default,
        int maxDegreeOfParallelism = 4)
    {
        if (videoRepository == null) throw new ArgumentNullException(nameof(videoRepository));
        if (maxDegreeOfParallelism < 1) maxDegreeOfParallelism = 1;

        // Load all indexed video records off the UI thread
        var allVideos = await Task.Run(() => videoRepository.GetAll().ToList(), cancellationToken);

        var result = new DuplicateScanResult
        {
            TotalFilesScanned = allVideos.Count
        };

        if (allVideos.Count == 0)
        {
            progress?.Report(new DuplicateScanProgress
            {
                CurrentStage = 4,
                TotalFiles = 0,
                StatusText = "No video files to scan."
            });
            return result;
        }

        // ===================================================================
        // Stage 1: Size match — group by identical byte size (free from index)
        // Only verify disk existence for files that actually share a size with others
        // ===================================================================
        progress?.Report(new DuplicateScanProgress
        {
            CurrentStage = 1,
            TotalFiles = allVideos.Count,
            ProcessedFiles = 0,
            StatusText = "Stage 1: Grouping by file size..."
        });

        var sizeCandidateVideos = allVideos
            .GroupBy(v => v.SizeBytes)
            .Where(g => g.Key > 0 && g.Count() > 1)
            .SelectMany(g => g)
            .Where(v => File.Exists(v.Path))
            .ToList();

        var sizeGroups = sizeCandidateVideos
            .GroupBy(v => v.SizeBytes)
            .Where(g => g.Count() > 1)
            .ToList();

        var stage1Candidates = sizeGroups.SelectMany(g => g).ToList();
        result.Stage1SizeCandidates = stage1Candidates.Count;

        if (stage1Candidates.Count == 0)
        {
            progress?.Report(new DuplicateScanProgress
            {
                CurrentStage = 4,
                TotalFiles = allVideos.Count,
                ProcessedFiles = allVideos.Count,
                Stage1SizeCandidates = 0,
                StatusText = "Scan complete: No duplicate size matches found."
            });
            return result;
        }

        // ===================================================================
        // Stage 2: Partial hash — within each size group, hash first + last 4MB
        // ===================================================================
        progress?.Report(new DuplicateScanProgress
        {
            CurrentStage = 2,
            TotalFiles = stage1Candidates.Count,
            ProcessedFiles = 0,
            Stage1SizeCandidates = stage1Candidates.Count,
            StatusText = $"Stage 2: Partial hashing {stage1Candidates.Count} size candidate(s)..."
        });

        int processedStage2 = 0;
        var parallelOptionsStage2 = new ParallelOptions
        {
            MaxDegreeOfParallelism = maxDegreeOfParallelism,
            CancellationToken = cancellationToken
        };

        await Parallel.ForEachAsync(stage1Candidates, parallelOptionsStage2, async (video, ct) =>
        {
            if (string.IsNullOrWhiteSpace(video.HashPartial))
            {
                // One unreadable file must not abandon the whole scan. Stage 1 checked File.Exists,
                // but a file can be deleted, moved or exclusively locked between that check and this
                // read - and an exception escaping here cancels the entire Parallel.ForEachAsync,
                // discarding every hash computed so far. Skip the file instead. Spec §4.8.
                try
                {
                    string pHash = await ComputePartialHashAsync(video.Path, ct);
                    video.HashPartial = pHash;
                    lock (videoRepository)
                    {
                        videoRepository.UpdatePartialHash(video.Id, pHash);
                    }
                }
                catch (OperationCanceledException)
                {
                    // The user cancelled the scan; that one really does stop everything.
                    throw;
                }
                catch (Exception ex)
                {
                    Serilog.Log.Warning(ex, "Partial hash failed for '{Path}'; excluding it from duplicate detection", video.Path);
                }
            }

            int current = Interlocked.Increment(ref processedStage2);
            if (current % 5 == 0 || current == stage1Candidates.Count)
            {
                progress?.Report(new DuplicateScanProgress
                {
                    CurrentStage = 2,
                    TotalFiles = stage1Candidates.Count,
                    ProcessedFiles = current,
                    Stage1SizeCandidates = stage1Candidates.Count,
                    StatusText = $"Stage 2: Partial hashed {current}/{stage1Candidates.Count} files..."
                });
            }
        });

        var partialGroups = stage1Candidates
            .Where(v => !string.IsNullOrWhiteSpace(v.HashPartial))
            .GroupBy(v => (v.SizeBytes, v.HashPartial))
            .Where(g => g.Count() > 1)
            .ToList();

        var stage2Candidates = partialGroups.SelectMany(g => g).ToList();
        result.Stage2PartialHashCandidates = stage2Candidates.Count;

        if (stage2Candidates.Count == 0)
        {
            progress?.Report(new DuplicateScanProgress
            {
                CurrentStage = 4,
                TotalFiles = allVideos.Count,
                ProcessedFiles = allVideos.Count,
                Stage1SizeCandidates = result.Stage1SizeCandidates,
                Stage2PartialHashCandidates = 0,
                StatusText = "Scan complete: No partial hash matches found."
            });
            return result;
        }

        // ===================================================================
        // Stage 3: Full hash — only for files whose partial hash also matches
        // ===================================================================
        result.Stage3FullHashCandidates = stage2Candidates.Count;

        progress?.Report(new DuplicateScanProgress
        {
            CurrentStage = 3,
            TotalFiles = stage2Candidates.Count,
            ProcessedFiles = 0,
            Stage1SizeCandidates = result.Stage1SizeCandidates,
            Stage2PartialHashCandidates = result.Stage2PartialHashCandidates,
            Stage3FullHashCandidates = stage2Candidates.Count,
            StatusText = $"Stage 3: Full hashing {stage2Candidates.Count} genuine candidate(s)..."
        });

        int processedStage3 = 0;
        var parallelOptionsStage3 = new ParallelOptions
        {
            MaxDegreeOfParallelism = maxDegreeOfParallelism,
            CancellationToken = cancellationToken
        };

        await Parallel.ForEachAsync(stage2Candidates, parallelOptionsStage3, async (video, ct) =>
        {
            if (string.IsNullOrWhiteSpace(video.HashFull))
            {
                // Same reasoning as Stage 2, and it costs more here: full hashing a large library is
                // the longest operation in the app, and losing it to one locked file is unacceptable.
                try
                {
                    string fHash = await ComputeFullHashAsync(video.Path, ct);
                    video.HashFull = fHash;
                    lock (videoRepository)
                    {
                        videoRepository.UpdateFullHash(video.Id, fHash);
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    Serilog.Log.Warning(ex, "Full hash failed for '{Path}'; excluding it from duplicate detection", video.Path);
                }
            }

            int current = Interlocked.Increment(ref processedStage3);
            if (current % 5 == 0 || current == stage2Candidates.Count)
            {
                progress?.Report(new DuplicateScanProgress
                {
                    CurrentStage = 3,
                    TotalFiles = stage2Candidates.Count,
                    ProcessedFiles = current,
                    Stage1SizeCandidates = result.Stage1SizeCandidates,
                    Stage2PartialHashCandidates = result.Stage2PartialHashCandidates,
                    Stage3FullHashCandidates = stage2Candidates.Count,
                    StatusText = $"Stage 3: Full hashed {current}/{stage2Candidates.Count} files..."
                });
            }
        });

        var fullGroups = stage2Candidates
            .Where(v => !string.IsNullOrWhiteSpace(v.HashFull))
            .GroupBy(v => (v.SizeBytes, v.HashFull))
            .Where(g => g.Count() > 1)
            .ToList();

        foreach (var group in fullGroups)
        {
            var dupGroup = new DuplicateGroup
            {
                SizeBytes = group.Key.SizeBytes,
                FullHash = group.Key.HashFull!,
                Videos = group.OrderBy(v => v.Path).ToList()
            };
            result.DuplicateGroups.Add(dupGroup);
        }

        result.TotalReclaimableBytes = result.DuplicateGroups.Sum(g => g.ReclaimableBytes);

        progress?.Report(new DuplicateScanProgress
        {
            CurrentStage = 4,
            TotalFiles = allVideos.Count,
            ProcessedFiles = allVideos.Count,
            Stage1SizeCandidates = result.Stage1SizeCandidates,
            Stage2PartialHashCandidates = result.Stage2PartialHashCandidates,
            Stage3FullHashCandidates = result.Stage3FullHashCandidates,
            DuplicateGroupsFound = result.DuplicateGroups.Count,
            TotalDuplicateFilesCount = result.TotalDuplicateFilesCount,
            TotalReclaimableBytes = result.TotalReclaimableBytes,
            StatusText = $"Scan complete: Found {result.DuplicateGroups.Count} duplicate group(s) ({result.TotalDuplicateFilesCount} duplicate files, {result.Stage3FullHashCandidates} reached Stage 3)."
        });

        return result;
    }

    // Implements spec §4.8: Partial hash - hashes first + last 4MB of file
    public static async Task<string> ComputePartialHashAsync(string filePath, CancellationToken cancellationToken = default)
    {
        await using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, useAsync: true);
        return await ComputePartialHashAsync(stream, cancellationToken);
    }

    public static async Task<string> ComputePartialHashAsync(Stream stream, CancellationToken cancellationToken = default)
    {
        long length = stream.Length;

        if (length == 0)
        {
            return "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855"; // Empty SHA-256
        }

        // Rented rather than allocated: an 8MB byte[] goes straight to the large object heap, and
        // Stage 2 allocates one per candidate file. Pooling keeps a full-library duplicate scan off
        // the LOH entirely. The rented array may be longer than requested, so every read of it below
        // is bounded to hashLength.
        int hashLength = length <= EightMB ? (int)length : EightMB;
        byte[] combinedBuffer = ArrayPool<byte>.Shared.Rent(hashLength);

        try
        {
            if (length <= EightMB)
            {
                await stream.ReadExactlyAsync(combinedBuffer.AsMemory(0, hashLength), cancellationToken);
            }
            else
            {
                // Read first 4MB
                await stream.ReadExactlyAsync(combinedBuffer.AsMemory(0, FourMB), cancellationToken);

                // Seek to last 4MB
                stream.Seek(length - FourMB, SeekOrigin.Begin);

                // Read last 4MB
                await stream.ReadExactlyAsync(combinedBuffer.AsMemory(FourMB, FourMB), cancellationToken);
            }

            byte[] hashBytes = SHA256.HashData(combinedBuffer.AsSpan(0, hashLength));
            return Convert.ToHexString(hashBytes).ToLowerInvariant();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(combinedBuffer);
        }
    }

    // Implements spec §4.8: Full hash - hashes entire file stream
    public static async Task<string> ComputeFullHashAsync(string filePath, CancellationToken cancellationToken = default)
    {
        await using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, useAsync: true);
        byte[] hashBytes = await SHA256.HashDataAsync(stream, cancellationToken);
        return Convert.ToHexString(hashBytes).ToLowerInvariant();
    }
}
